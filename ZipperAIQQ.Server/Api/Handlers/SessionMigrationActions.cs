using System.Text.Json;
using Serilog;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Sessions;

namespace ZipperAIQQ.Server.Api.Handlers;

/// <summary>
/// 预演一次历史会话迁移（<c>previewSessionMigration</c>）：各表影响行数 + 冲突提示，**只读**。
/// </summary>
/// <remarks>
/// <para>
/// 客户端「迁移到…」的二次确认框就靠它：先看清楚"会动多少行、有什么冲突"，
/// 再决定要不要真的迁。**行数是预览时算的**，真正执行时可能因为新消息到达而变多 ——
/// 所以 <c>migrateSession</c> 会再回一次实际行数，客户端应当以执行结果为准。
/// </para>
/// <para>
/// 权限口径与<a>该 action 家族</a>（<c>purgeSession</c> / <c>rollbackExpress</c> / <c>restartServer</c>）
/// 一致：**HTTP 层的 <c>HttpAccessPolicy</c> 就是那道门** —— loopback 免验、非 loopback 强制 token，
/// 拿到 token 的人才发得出命令。<see cref="IApiAction"/> 只收到 <c>payload</c>，拿不到调用者身份，
/// 所以这里不存在"按角色再判一次"的位置；真正的"谁是主人"判定发生在写库入口（<c>setOwner</c> /
/// <c>bindQqBotOwner</c>）。写操作照惯例留一条审计。
/// </para>
/// </remarks>
public sealed class PreviewSessionMigrationAction : IApiAction
{
    private readonly ISessionMigrationStore _migrations;

    public PreviewSessionMigrationAction(ISessionMigrationStore migrations)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        _migrations = migrations;
    }

    public string Name => "previewSessionMigration";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var (from, to) = ReadSessions(payload);

        var preview = await TranslateAsync(() => _migrations.PreviewAsync(from, to, ct))
            .ConfigureAwait(false);

        return new
        {
            from = preview.FromSessionId,
            to = preview.ToSessionId,
            tables = preview.Tables.Select(t => new { name = t.Name, rows = t.Rows }).ToList(),
            warnings = preview.Warnings,
        };
    }

    /// <summary>读 <c>{from, to}</c>；缺一个就 400（不猜、不默认）。</summary>
    internal static (string From, string To) ReadSessions(JsonElement payload)
    {
        var from = ReadRequiredString(payload, "from");
        var to = ReadRequiredString(payload, "to");
        return (from, to);
    }

    /// <summary>
    /// 把存储层的 <see cref="SessionMigrationException"/>（前置条件问题）翻成 <c>400 + 中文原因</c>。
    /// </summary>
    /// <remarks>
    /// 不翻的话 dispatcher 会统一按 <c>500</c> 处理，客户端就只能看到"服务端处理失败"，
    /// 明明是自己把 <c>from</c> 写成群号却看不出原因 —— 这正是「失败要可读」要避免的形态。
    /// </remarks>
    internal static async Task<T> TranslateAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (SessionMigrationException ex)
        {
            throw new ApiException(ApiResponse.BadRequest, ex.Message);
        }
    }

    internal static string ReadRequiredString(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty(name, out var node) ||
            node.ValueKind != JsonValueKind.String)
        {
            throw new ApiException(
                ApiResponse.BadRequest, $"payload 需要 {name}（字符串，会话 ID）。");
        }

        var text = (node.GetString() ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            throw new ApiException(ApiResponse.BadRequest, $"{name} 不能为空。");
        }

        return text;
    }
}

/// <summary>
/// 执行迁移（<c>migrateSession</c>）：把旧私聊会话的数据一次性改写到官方平台的私聊会话。
/// </summary>
/// <remarks>
/// <para>
/// 前置校验一律 <c>400 + 中文原因</c>：<c>from</c> 必须 <c>qq:p*</c>、<c>to</c> 必须 <c>qqbot:p*</c>、
/// 群聊一律拒绝、<c>from == to</c> 拒绝、目标不存在拒绝。客户端拿到原因就能自己修参数。
/// </para>
/// <para>
/// <c>migrationId</c> 必须回显给用户 —— 它是**回滚的唯一凭据**，丢了就只能靠整库备份。
/// </para>
/// </remarks>
public sealed class MigrateSessionAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly ISessionMigrationStore _migrations;
    private readonly IConfigStore _configs;
    private readonly ISessionNameResolver _names;
    private readonly ILogger _logger;

    public MigrateSessionAction(
        ISessionMigrationStore migrations,
        IConfigStore configs,
        ISessionNameResolver names,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        ArgumentNullException.ThrowIfNull(configs);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(logger);

        _migrations = migrations;
        _configs = configs;
        _names = names;
        _logger = logger;
    }

    public string Name => "migrateSession";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var (from, to) = PreviewSessionMigrationAction.ReadSessions(payload);

        // 人工路径一律 createTargetSession: false —— 目标必须是**已经存在**的会话。
        // 允许人工创建目标，就等于允许把历史写进一个谁也没验证过的会话（设计 §B6.5 安全约束）。
        var result = await PreviewSessionMigrationAction
            .TranslateAsync(() => _migrations.MigrateAsync(from, to, createTargetSession: false, ct))
            .ConfigureAwait(false);

        // 会话显示名会跟着变（旧会话消失、新会话有历史），让缓存立刻失效
        _names.Invalidate();

        await _configs
            .AppendAuditAsync(
                "migrateSession", Actor, $"{result.FromSessionId} → {result.ToSessionId}", ct)
            .ConfigureAwait(false);

        _logger.Information(
            "手工迁移完成：{From} → {To}（migrationId={MigrationId}）",
            result.FromSessionId, result.ToSessionId, result.MigrationId);

        return new
        {
            ok = true,
            migrationId = result.MigrationId,
            from = result.FromSessionId,
            to = result.ToSessionId,
            atMs = result.AtMs,
            tables = result.Tables.Select(t => new { name = t.Name, rows = t.Rows }).ToList(),
            warnings = result.Warnings,
        };
    }
}

/// <summary>
/// 回滚一次迁移（<c>revertSessionMigration</c>）：按备份把"这次搬过来的行"还原回旧会话。
/// </summary>
/// <remarks>
/// 只还原这次迁移搬过来的行 —— 目标会话在迁移之后自己产生的新数据留在原地。
/// 无差别地把目标会话下的行全搬回去会把两段历史搅在一起，那比不回滚更糟。
/// </remarks>
public sealed class RevertSessionMigrationAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly ISessionMigrationStore _migrations;
    private readonly IConfigStore _configs;
    private readonly ISessionNameResolver _names;
    private readonly ILogger _logger;

    public RevertSessionMigrationAction(
        ISessionMigrationStore migrations,
        IConfigStore configs,
        ISessionNameResolver names,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        ArgumentNullException.ThrowIfNull(configs);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(logger);

        _migrations = migrations;
        _configs = configs;
        _names = names;
        _logger = logger;
    }

    public string Name => "revertSessionMigration";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var migrationId = PreviewSessionMigrationAction.ReadRequiredString(payload, "migrationId");

        var result = await PreviewSessionMigrationAction
            .TranslateAsync(() => _migrations.RevertAsync(migrationId, ct))
            .ConfigureAwait(false);

        _names.Invalidate();

        await _configs
            .AppendAuditAsync(
                "revertSessionMigration", Actor, $"{migrationId}（{result.ToSessionId} → {result.FromSessionId}）", ct)
            .ConfigureAwait(false);

        _logger.Information(
            "迁移已回滚：{MigrationId}（{To} → {From}）",
            migrationId, result.ToSessionId, result.FromSessionId);

        return new
        {
            ok = true,
            migrationId = result.MigrationId,
            from = result.FromSessionId,
            to = result.ToSessionId,
            atMs = result.AtMs,
            tables = result.Tables.Select(t => new { name = t.Name, rows = t.Rows }).ToList(),
            warnings = result.Warnings,
        };
    }
}
