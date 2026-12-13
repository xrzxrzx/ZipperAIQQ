using Serilog;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Sessions;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Identity;

/// <summary>自动迁移的结局（调用方只记录，不据此改绑定结果）。</summary>
public enum OwnerPrivateChatMigrationOutcome
{
    /// <summary>主人绑定成功，且旧私聊历史已经搬过来。</summary>
    Migrated,

    /// <summary>开关关着（<c>qqbot.autoMigrateOwnerPrivateChat=false</c>），只走人工迁移。</summary>
    Disabled,

    /// <summary>没有旧主人（全新部署），没有可迁移的会话。</summary>
    NoLegacyOwner,

    /// <summary>旧主人配了，但库里没有他的私聊会话（从没聊过）。</summary>
    NoLegacyChat,

    /// <summary>迁移尝试失败（已记 Warning，**不影响绑定**）。</summary>
    Failed,
}

/// <summary>一次自动迁移的结果。</summary>
/// <param name="Outcome">结局。</param>
/// <param name="Reason">给人看的一句话（进日志，也可回显）。</param>
/// <param name="Result">成功时的迁移明细；其余情况为 <c>null</c>。</param>
public sealed record OwnerPrivateChatMigrationReport(
    OwnerPrivateChatMigrationOutcome Outcome,
    string Reason,
    SessionMigrationResult? Result)
{
    /// <summary>是否真的迁了。</summary>
    public bool Migrated => Outcome == OwnerPrivateChatMigrationOutcome.Migrated;
}

/// <summary>
/// 「主人绑定成功后，把 NapCat 时代的私聊历史搬到官方平台」（B6.5 自动路径）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么私聊可以自动，群聊不行</b>：官方平台没有"群号 ↔ group_openid"的映射
/// （B0 §3.5 实测），群目标只能靠人猜；而私聊的对应关系在**主人绑定那一刻**就确定了 ——
/// 旧主人是 <c>access.qq.owner</c>（QQ 号），新主人是 <c>access.qqbot.owner</c>（openid），
/// 于是 <c>qq:p&lt;旧QQ号&gt;</c> → <c>qqbot:p&lt;新openid&gt;</c> 是唯一确定的，不需要任何人做决定。
/// </para>
/// <para>
/// <b>绝不抛异常</b>：它挂在「绑定主人」的成功路径上。迁移失败最多是"历史没搬过来"，
/// 而绑定失败意味着**新平台没有主人** —— 后者严重得多。所以这里全部吞掉并记 Warning。
/// </para>
/// <para>
/// <b>为什么目标允许被创建</b>：刚绑定时目标会话还没人说过话，库里没有它的行；
/// 而这条路径的对应关系已经确定，创建 Sessions 行是安全的。人工路径仍然要求目标已存在
/// （见 <see cref="ISessionMigrationStore.MigrateAsync"/> 的 <c>createTargetSession</c> 说明）。
/// </para>
/// </remarks>
public sealed class QqBotOwnerMigration
{
    /// <summary>自动迁移开关的运行期键（**默认开**；写 <c>false</c> / <c>0</c> 关闭）。</summary>
    public const string AutoMigrateKey = "qqbot.autoMigrateOwnerPrivateChat";

    /// <summary>旧（NapCat）平台标识 —— 旧主人 QQ 号所在的平台。</summary>
    public const string LegacyPlatform = AccessKeys.DefaultPlatform;

    private readonly ISessionMigrationStore _migrations;
    private readonly IRuntimeSettingsStore _settings;
    private readonly IConfigStore _configs;
    private readonly ISessionNameResolver _names;
    private readonly ILogger _logger;

    public QqBotOwnerMigration(
        ISessionMigrationStore migrations,
        IRuntimeSettingsStore settings,
        IConfigStore configs,
        ISessionNameResolver names,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(configs);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(logger);

        _migrations = migrations;
        _settings = settings;
        _configs = configs;
        _names = names;
        _logger = logger;
    }

    /// <summary>
    /// 绑定主人成功后调用：把 <c>qq:p&lt;旧主人QQ号&gt;</c> 的历史迁到 <c>qqbot:p&lt;新主人openid&gt;</c>。
    /// </summary>
    /// <param name="openId">刚绑定的官方平台主人 openid（非空）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>结局（**不抛异常**）。</returns>
    public async Task<OwnerPrivateChatMigrationReport> TryMigrateOwnerPrivateChatAsync(
        string openId, CancellationToken ct = default)
    {
        try
        {
            if (!await IsEnabledAsync(ct).ConfigureAwait(false))
            {
                return new OwnerPrivateChatMigrationReport(
                    OwnerPrivateChatMigrationOutcome.Disabled,
                    $"自动迁移已关闭（{AutoMigrateKey}=false），旧私聊历史需要人工迁移。",
                    null);
            }

            if (string.IsNullOrWhiteSpace(openId))
            {
                return new OwnerPrivateChatMigrationReport(
                    OwnerPrivateChatMigrationOutcome.NoLegacyOwner,
                    "没有拿到新主人 openid，跳过自动迁移。",
                    null);
            }

            var legacyOwner = (await AccessSettings
                .GetOwnerAsync(_settings, LegacyPlatform, ct).ConfigureAwait(false))?.Trim();

            if (string.IsNullOrWhiteSpace(legacyOwner))
            {
                return new OwnerPrivateChatMigrationReport(
                    OwnerPrivateChatMigrationOutcome.NoLegacyOwner,
                    $"没有配置旧主人（access.{LegacyPlatform}.owner），这是全新部署，没有可迁移的历史。",
                    null);
            }

            var from = $"qq:p{legacyOwner}";
            if (!await _migrations.SessionExistsAsync(from, ct).ConfigureAwait(false))
            {
                return new OwnerPrivateChatMigrationReport(
                    OwnerPrivateChatMigrationOutcome.NoLegacyChat,
                    $"旧主人私聊会话 {from} 在库里没有数据（从没聊过），跳过自动迁移。",
                    null);
            }

            var to = $"qqbot:p{openId.Trim()}";
            var result = await _migrations
                .MigrateAsync(from, to, createTargetSession: true, ct)
                .ConfigureAwait(false);

            _names.Invalidate();

            await _configs
                .AppendAuditAsync(
                    "migrateSessionAuto",
                    "qqbot-claim",
                    $"{from} → {to}；{DescribeTables(result.Tables)}；migrationId={result.MigrationId}",
                    ct)
                .ConfigureAwait(false);

            _logger.Information(
                "主人绑定后自动迁移完成：{From} → {To}（{Tables}，migrationId={MigrationId}）",
                from,
                to,
                DescribeTables(result.Tables),
                result.MigrationId);

            return new OwnerPrivateChatMigrationReport(
                OwnerPrivateChatMigrationOutcome.Migrated,
                $"已把旧主人私聊的历史迁到官方平台（{DescribeTables(result.Tables)}）。",
                result);
        }
        catch (OperationCanceledException)
        {
            // 停机 / 取消不是错误，也不该让绑定流程看到异常
            return new OwnerPrivateChatMigrationReport(
                OwnerPrivateChatMigrationOutcome.Failed, "自动迁移被取消。", null);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "主人绑定后的自动迁移失败（绑定本身不受影响）");
            return new OwnerPrivateChatMigrationReport(
                OwnerPrivateChatMigrationOutcome.Failed,
                $"自动迁移失败（不影响绑定）：{ex.Message}",
                null);
        }
    }

    /// <summary>开关是否打开（键缺失 = 打开；写 <c>false</c> / <c>0</c> / <c>off</c> / <c>no</c> 关闭）。</summary>
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        var raw = await _settings.GetAsync(AutoMigrateKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "false" or "0" or "off" or "no" => false,
            _ => true,
        };
    }

    private static string DescribeTables(IReadOnlyList<SessionMigrationTableRows> tables) =>
        string.Join("；", tables.Where(t => t.Rows > 0).Select(t => $"{t.Name} {t.Rows} 行"));
}
