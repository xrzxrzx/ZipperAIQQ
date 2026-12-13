using System.Security.Cryptography;
using Serilog;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Identity;

/// <summary>
/// 「待认领主人」的快照（G3 第 1 步的落库形态）。
/// </summary>
/// <remarks>
/// <see cref="ClaimCode"/> 与 <see cref="OpenId"/> 是**两件事**：
/// openid 是"谁来认领"，口令是"证明他有资格认领"。
/// 空快照用 <see cref="Empty"/>，别用 <c>null</c> —— 调用方（状态接口）每次都渲染同一组字段，
/// 少一层 null 判断就少一处空引用。
/// </remarks>
public sealed record QqBotClaimState
{
    /// <summary>没有任何待认领记录。</summary>
    public static readonly QqBotClaimState Empty = new();

    /// <summary>待认领的 <c>user_openid</c>（32 位大写十六进制）。</summary>
    public string? OpenId { get; init; }

    /// <summary>昵称（事件里带的，可能为空）。</summary>
    public string? Nickname { get; init; }

    /// <summary>首次发言时间（认领记录的产生时刻）。</summary>
    public DateTimeOffset? SeenAt { get; init; }

    /// <summary>一次性确认口令（服务端生成，只在客户端可见）。</summary>
    public string? ClaimCode { get; init; }

    /// <summary>是否有待认领记录。</summary>
    public bool HasPendingClaim => !string.IsNullOrWhiteSpace(OpenId);
}

/// <summary>绑定尝试的结局（调用方据此映射 HTTP 码与文案）。</summary>
public enum QqBotBindOutcome
{
    /// <summary>绑定成功，主人已写入 <c>access.qqbot.owner</c>。</summary>
    Bound,

    /// <summary>没有任何待认领记录（机器人还没收到过私聊）。</summary>
    NoPendingClaim,

    /// <summary>已经有主人 —— **拒绝覆盖**（防抢绑）。</summary>
    AlreadyBound,

    /// <summary>口令不匹配。</summary>
    CodeMismatch,

    /// <summary>提交的 openid 与待认领记录不是同一个。</summary>
    OpenIdMismatch,
}

/// <summary>绑定结果：结局 + 一句可以直接展示给人的原因。</summary>
public sealed record QqBotBindResult(QqBotBindOutcome Outcome, string Reason)
{
    /// <summary>是否成功。</summary>
    public bool Ok => Outcome == QqBotBindOutcome.Bound;
}

/// <summary>
/// QQ 官方平台的**主人认领状态机**（迁移方案 G3 / B3 / Q-3）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不能沿用 NapCat 的做法：那边「主人是谁」是**从好友列表里点选**的；
/// 官方平台的好友列表 / 群列表 / 群成员列表实测全 404 / 400（B0 §3.5），一个候选人都拿不到。
/// 于是身份只能这样建立：**第一个给机器人发私聊的人先被记下来（待认领），再由客户端用口令确认**。
/// </para>
/// <para>
/// <b>威胁模型（Q-3 明确写下）</b>：
/// </para>
/// <list type="bullet">
///   <item>
///     <b>口令防的是"能连到 HTTP API 但不是主人的人"</b> —— 本机其他程序、同一局域网里
///     误配了地址的客户端、被顺手打开的管理页。他们能看到 <c>getQqBotStatus</c> 的字段就也能
///     尝试 <c>bindQqBotOwner</c>；口令把"看到 openid"与"能把自己设成主人"这两件事分开。
///     <b>所以口令只在客户端可见、且一次性</b>：绑定成功后立即清掉。
///   </item>
///   <item>
///     <b>口令不防 QQ 侧冒充</b>：如果别人先在 QQ 上给机器人发私聊，被记成"待认领"的是他。
///     挡住这种情况的是「先认领 + 客户端确认」这两步本身 —— 真主人打开客户端会看到
///     <b>一个陌生的 openid 在待认领</b>，于是不去确认（必要时清掉记录让他重新发）。
///     换句话说：口令解决"谁能写库"，QQ 侧归属由"谁先发 + 人工看一眼"解决。
///   </item>
///   <item>
///     <b>已有主人时一律拒绝覆盖</b>：转移主人必须走「人员与名单」里的显式清空，
///     不给"再发一次私聊就能顶掉"的口子。
///   </item>
/// </list>
/// <para>
/// 存储：复用 <see cref="IRuntimeSettingsStore"/>（<c>RuntimeSettings</c> 表，KV），不新造表 ——
/// 这是**四行状态**，不是一张业务表；键名见 <see cref="ClaimOpenIdKey"/> 等常量。
/// 清空用"写空串"实现（存储层没有 delete），读取时空串视同不存在。
/// </para>
/// <para>
/// 并发：写路径（记录首个发送者 / 生成口令 / 绑定）全部串在一把 <see cref="SemaphoreSlim"/> 上。
/// 路由层每个事件都在跑，两条私聊同时到就会出现两个"第一个"—— 状态机必须自己串行化。
/// </para>
/// </remarks>
public sealed class QqBotOwnerBinding
{
    /// <summary>本状态机所属的平台标识（唯一出处，不写字面量）。</summary>
    public const string Platform = AccessKeys.QqBotPlatform;

    /// <summary>待认领的 <c>user_openid</c>。</summary>
    public const string ClaimOpenIdKey = "qqbot.claim.openid";

    /// <summary>待认领者的昵称（只用于显示）。</summary>
    public const string ClaimNicknameKey = "qqbot.claim.nickname";

    /// <summary>待认领记录的创建时间（ISO 8601 round-trip）。</summary>
    public const string ClaimSeenAtKey = "qqbot.claim.seenAt";

    /// <summary>一次性确认口令。</summary>
    public const string ClaimCodeKey = "qqbot.claim.code";

    /// <summary>口令长度。</summary>
    public const int ClaimCodeLength = 8;

    /// <summary>口令字符集：去掉容易看错的 <c>0/O/1/I</c>，长度凑成整齐的 32。</summary>
    private const string ClaimCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly IRuntimeSettingsStore _settings;
    private readonly OwnerService _owners;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public QqBotOwnerBinding(
        IRuntimeSettingsStore settings,
        OwnerService owners,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(owners);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _owners = owners;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 路由层的钩子：**只认第一个给 qqbot 发私聊的人**，把他记成「待认领主人」。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么只认**私聊**：群里的 <c>member_openid</c> 是"某人在某群"的身份，
    /// 与私聊里那个 <c>user_openid</c> 不是同一份语义（G3 的会话 ID 用私聊 openid）；
    /// 而且群里谁先说一句话的概率远高于"主人先来私聊"，若不限私聊，
    /// 一条群消息就能把待认领记录占掉 —— 那等于给陌生人一个免口令的抢绑入口。
    /// </para>
    /// <para>
    /// <b>不抛异常</b>：它挂在消息主路径上，认领记录写失败最多是"客户端看不到待认领"，
    /// 绝不能因为一行记账把整条消息的处理打断。
    /// </para>
    /// </remarks>
    /// <param name="sender">消息发送者。</param>
    /// <param name="chat">消息所在会话。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task RecordFirstSenderAsync(
        SenderInfo sender, ChatRef chat, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(chat);

        if (!string.Equals(chat.Platform, Platform, StringComparison.OrdinalIgnoreCase)
            || chat.Type != ChatType.Private
            || string.IsNullOrWhiteSpace(sender.UserId)
            || string.Equals(sender.UserId, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 已有主人：认领阶段结束，不再记录（也不覆盖）
                if (!string.IsNullOrWhiteSpace(await GetOwnerAsync(ct).ConfigureAwait(false)))
                {
                    return;
                }

                var state = await ReadStateAsync(ct).ConfigureAwait(false);
                if (state.HasPendingClaim)
                {
                    // 只有"第一个"算：后来者一个字都不写
                    return;
                }

                var seenAt = _time.GetUtcNow();
                await _settings.SetAsync(ClaimOpenIdKey, sender.UserId.Trim(), ct).ConfigureAwait(false);
                await _settings
                    .SetAsync(ClaimNicknameKey, sender.Nickname ?? string.Empty, ct)
                    .ConfigureAwait(false);
                await _settings
                    .SetAsync(ClaimSeenAtKey, seenAt.ToString("O"), ct)
                    .ConfigureAwait(false);
                await _settings.SetAsync(ClaimCodeKey, NewClaimCode(), ct).ConfigureAwait(false);

                _logger.Information(
                    "QQ 官方平台：记录待认领主人 {OpenId}（首次私聊于 {SeenAt:O}），需客户端确认后才生效",
                    Mask(sender.UserId),
                    seenAt);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // 停机 / 取消：不是错误，也不是"要重试"的信号
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "记录 QQ 官方平台待认领主人失败（不影响消息处理）");
        }
    }

    /// <summary>读当前认领状态（不生成口令）。</summary>
    public Task<QqBotClaimState> GetStateAsync(CancellationToken ct = default) =>
        ReadStateAsync(ct);

    /// <summary>
    /// 读当前认领状态，**并在需要时补生成口令**。
    /// </summary>
    /// <remarks>
    /// 状态接口用它：认领记录是路由层写的（那时还没有客户端来问），口令则必须是
    /// "客户端看得到"的东西 —— 让它在这里补生成，比"路由层顺手造一个口令"更贴合 Q-3 的语义
    /// （口令是给客户端确认用的，不是给路由用的）。
    /// </remarks>
    public async Task<QqBotClaimState> EnsureClaimCodeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await ReadStateAsync(ct).ConfigureAwait(false);
            if (!state.HasPendingClaim || !string.IsNullOrWhiteSpace(state.ClaimCode))
            {
                return state;
            }

            var code = NewClaimCode();
            await _settings.SetAsync(ClaimCodeKey, code, ct).ConfigureAwait(false);
            return state with { ClaimCode = code };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 绑定主人：<c>openid</c> + 口令都要与待认领记录一致，成功才写 <c>access.qqbot.owner</c>。
    /// </summary>
    /// <remarks>
    /// 写主人走 <see cref="OwnerService"/>（唯一写入口）：它会同步昵称、让权限解析器立即生效、
    /// 触发主人放行范围刷新、并留一条审计 —— 这里不再自己拼一套写库逻辑。
    /// </remarks>
    public async Task<QqBotBindResult> BindAsync(
        string openId, string code, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(openId);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var currentOwner = await GetOwnerAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(currentOwner))
            {
                return new QqBotBindResult(
                    QqBotBindOutcome.AlreadyBound,
                    $"已有主人（{Mask(currentOwner)}），不覆盖。要换主人请先在「人员与名单」里清空 QQ（官方）的主人。");
            }

            var state = await ReadStateAsync(ct).ConfigureAwait(false);
            if (!state.HasPendingClaim)
            {
                return new QqBotBindResult(
                    QqBotBindOutcome.NoPendingClaim,
                    "没有待认领记录：先让机器人在 QQ 上收到一条私聊（第一个私聊的人会被记下），再来确认。");
            }

            if (!string.Equals(state.OpenId, openId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new QqBotBindResult(
                    QqBotBindOutcome.OpenIdMismatch,
                    $"待认领的是 {Mask(state.OpenId)}，与提交的 openid 不一致；请刷新后重试。");
            }

            // 口令比对：**大小写不敏感 + 忽略首尾空白**（人手工搬一串 8 位大写字符，
            // 复制时带上空格、或客户端做了小写化，都不该变成"口令错了"）。
            if (!string.Equals(
                    state.ClaimCode?.Trim(), code.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new QqBotBindResult(
                    QqBotBindOutcome.CodeMismatch,
                    "口令不匹配（口令只在客户端显示，绑定成功后即失效）。");
            }

            await _owners
                .SetOwnerAsync(Platform, state.OpenId!, state.Nickname, "qqbot-claim", ct)
                .ConfigureAwait(false);

            // 一次性：绑定成功就把待认领与口令一起清掉
            await ClearClaimAsync(ct).ConfigureAwait(false);

            _logger.Information(
                "QQ 官方平台：主人已认领 {OpenId}（openid 绑定，换 AppID 会失效）", Mask(state.OpenId));

            return new QqBotBindResult(QqBotBindOutcome.Bound, "绑定成功，已生效。");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 打码显示 openid / appId（日志与界面共用一份口径）。
    /// </summary>
    /// <remarks>
    /// 32 位 openid 在界面上完整展示会挤爆表格，而"能看到一半"已经足够人工比对；
    /// 日志里一律用打码值 —— openid 本身不是机密，但它等同于这个平台的账号，不该到处明文。
    /// </remarks>
    public static string? Mask(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        return text.Length <= 8 ? "****" : $"{text[..4]}…{text[^4..]}";
    }

    private async Task<string?> GetOwnerAsync(CancellationToken ct) =>
        (await AccessSettings.GetOwnerAsync(_settings, Platform, ct).ConfigureAwait(false))?.Trim();

    private async Task<QqBotClaimState> ReadStateAsync(CancellationToken ct)
    {
        var openId = Trimmed(await _settings.GetAsync(ClaimOpenIdKey, ct).ConfigureAwait(false));
        if (openId is null)
        {
            return QqBotClaimState.Empty;
        }

        var nickname = Trimmed(await _settings.GetAsync(ClaimNicknameKey, ct).ConfigureAwait(false));
        var seenAtRaw = Trimmed(await _settings.GetAsync(ClaimSeenAtKey, ct).ConfigureAwait(false));
        var code = Trimmed(await _settings.GetAsync(ClaimCodeKey, ct).ConfigureAwait(false));

        return new QqBotClaimState
        {
            OpenId = openId,
            Nickname = nickname,
            // 时间解析失败不当错误：待认领记录还能用，只是界面上少一个时间戳
            SeenAt = DateTimeOffset.TryParse(seenAtRaw, out var parsed) ? parsed : null,
            ClaimCode = code,
        };
    }

    /// <summary>清空待认领记录（写空串 —— 存储层没有 delete，读取时空串视同不存在）。</summary>
    private async Task ClearClaimAsync(CancellationToken ct)
    {
        await _settings.SetAsync(ClaimOpenIdKey, string.Empty, ct).ConfigureAwait(false);
        await _settings.SetAsync(ClaimNicknameKey, string.Empty, ct).ConfigureAwait(false);
        await _settings.SetAsync(ClaimSeenAtKey, string.Empty, ct).ConfigureAwait(false);
        await _settings.SetAsync(ClaimCodeKey, string.Empty, ct).ConfigureAwait(false);
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>生成一次性口令（密码学随机，不用 <see cref="Random"/>：这不是"随便挑一个"的场合）。</summary>
    private static string NewClaimCode() =>
        RandomNumberGenerator.GetString(ClaimCodeAlphabet, ClaimCodeLength);
}
