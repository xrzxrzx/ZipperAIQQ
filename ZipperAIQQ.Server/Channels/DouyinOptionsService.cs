using Serilog;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Channels;

/// <summary>抖音 sidecar 的**可热更新**配置快照（决策七：客户端要能改）。</summary>
/// <remarks>
/// 2026-10-28：**删掉 <c>AllowedSessions</c>** —— 会话白名单统一到「人员与名单」
/// 的 <c>access.douyin.whitelist</c>（与 QQ 同一套 <c>IChatFilter</c>）。
/// 同一个概念两处配置必然漂移，这次是用户直接问出来的。
/// </remarks>
public sealed record DouyinSnapshot(
    bool Enabled,
    string? Token,
    int SendTimeoutMs,
    int MaxTextLength,
    int QueryTimeoutMs,
    string Driver = DouyinDriver.Web)
{
    /// <summary>
    /// 评论区回复（写开关 / @ 通知 / 自动回复 / 日配额 …）的当前配置。
    /// 客户端可在「第三方平台 → 抖音」里改，保存即生效；没配过就沿用启动配置（<c>douyin.comment*</c>）。
    /// </summary>
    public DouyinCommentOptions Comment { get; init; } = new();

    /// <summary>转成通道用的不可变配置。</summary>
    public DouyinOptions ToOptions() => new()
    {
        Enabled = Enabled,
        Token = Token,
        SendTimeoutMs = SendTimeoutMs,
        MaxTextLength = MaxTextLength,
        QueryTimeoutMs = QueryTimeoutMs,
        Driver = Driver,
        Comment = Comment,
    };
}

/// <summary>
/// 抖音 sidecar 配置（客户端可改）：优先读 <c>RuntimeSettings</c>，没有则用启动配置。
/// </summary>
/// <remarks>
/// <para>
/// 与 <see cref="External.ExternalOptionsService"/> 同一套路（决策七要求"参考 WS 通道的配置逻辑"）：
/// 启动时灌一次 → 客户端保存就写库 + 立刻生效 → 读的人只看 <see cref="Current"/>。
/// </para>
/// <para>
/// <b>token 加密落库</b>（<c>douyin.tokenCipher</c>）：沿用 LLM key 的做法（Data Protection）。
/// 客户端只看到 <c>tokenConfigured</c>，明文永不回显、永不进日志。
/// </para>
/// <para>
/// 改了 <see cref="Enabled"/> 不会热启停端点（端点每次请求都读快照，所以下一次连接就生效）；
/// 改了白名单/超时/长度则通过 <see cref="Changed"/> 推给 <see cref="DouyinChannel"/>。
/// </para>
/// </remarks>
public sealed class DouyinOptionsService
{
    public const string EnabledKey = "douyin.enabled";
    public const string TokenCipherKey = "douyin.tokenCipher";

    /// <summary>
    /// 老的会话白名单键（**已废弃**）：只用于一次性迁移到 <c>access.douyin.whitelist</c>。
    /// </summary>
    public const string LegacyAllowedSessionsKey = "douyin.allowedSessions";

    public const string SendTimeoutKey = "douyin.sendTimeoutMs";
    public const string MaxTextLengthKey = "douyin.maxTextLength";
    public const string QueryTimeoutKey = "douyin.queryTimeoutMs";

    /// <summary>底座驱动（<c>web</c> / <c>im</c>）：见 <see cref="DouyinDriver"/>。</summary>
    public const string DriverKey = "douyin.driver";

    // ── 评论区回复（B5 / BUG-07）：客户端在「第三方平台 → 抖音」里可改 ──
    // 以前这几个只从 startup 的 server.yaml 读（DouyinCommentOptions 默认全关），
    // 界面上改不了，结果"评论区 @ 了也不回"只能在配置文件里摸黑改。
    public const string CommentWriteEnabledKey = "douyin.commentWriteEnabled";
    public const string CommentNoticeEnabledKey = "douyin.commentNoticeEnabled";
    public const string CommentNoticeAutoReplyEnabledKey = "douyin.commentNoticeAutoReplyEnabled";
    public const string CommentReplyPerDayKey = "douyin.commentReplyPerDay";
    public const string CommentReplyIntervalSecondsKey = "douyin.commentReplyIntervalSeconds";
    public const string CommentReplyOncePerTargetKey = "douyin.commentReplyOncePerTarget";
    public const string CommentTimeoutSecondsKey = "douyin.commentTimeoutSeconds";

    /// <summary>迁移目标平台名（与通道一致）。</summary>
    private const string PlatformName = DouyinChannel.PlatformName;

    private readonly IRuntimeSettingsStore _settings;
    private readonly ServerOptions _bootstrap;
    private readonly ISecretProtector _protector;
    private readonly ILogger _logger;

    private volatile DouyinSnapshot _current;

    public DouyinOptionsService(
        IRuntimeSettingsStore settings,
        ServerOptions bootstrap,
        ISecretProtector protector,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _bootstrap = bootstrap;
        _protector = protector;
        _logger = logger;

        var d = bootstrap.Douyin;
        _current = new DouyinSnapshot(
            d.Enabled, d.Token, d.SendTimeoutMs, d.MaxTextLength, d.QueryTimeoutMs, d.Driver)
        {
            Comment = d.Comment,
        };
    }

    /// <summary>当前生效的配置。</summary>
    public DouyinSnapshot Current => _current;

    /// <summary>配置变更（通道据此刷新白名单 / 超时）。</summary>
    public event Action? Changed;

    /// <summary>从库里读回配置；没有的键沿用启动配置（升级前部署零迁移）。</summary>
    /// <remarks>
    /// 2026-10-28：**会话白名单已并入「人员与名单」**（<c>access.douyin.whitelist</c>）。
    /// 这里做一次**幂等迁移**：老的 <c>douyin.allowedSessions</c> 有值、而名单还是空的时候搬过去，
    /// 搬完清空老键 —— 用户不需要手工重配。
    /// </remarks>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await MigrateLegacyAllowedSessionsAsync(ct).ConfigureAwait(false);

        var enabledRaw = await _settings.GetAsync(EnabledKey, ct).ConfigureAwait(false);
        var cipher = await _settings.GetAsync(TokenCipherKey, ct).ConfigureAwait(false);
        var sendRaw = await _settings.GetAsync(SendTimeoutKey, ct).ConfigureAwait(false);
        var lengthRaw = await _settings.GetAsync(MaxTextLengthKey, ct).ConfigureAwait(false);
        var queryRaw = await _settings.GetAsync(QueryTimeoutKey, ct).ConfigureAwait(false);
        var driverRaw = await _settings.GetAsync(DriverKey, ct).ConfigureAwait(false);
        var cwRaw = await _settings.GetAsync(CommentWriteEnabledKey, ct).ConfigureAwait(false);
        var cnRaw = await _settings.GetAsync(CommentNoticeEnabledKey, ct).ConfigureAwait(false);
        var caRaw = await _settings.GetAsync(CommentNoticeAutoReplyEnabledKey, ct).ConfigureAwait(false);
        var cdRaw = await _settings.GetAsync(CommentReplyPerDayKey, ct).ConfigureAwait(false);
        var ciRaw = await _settings.GetAsync(CommentReplyIntervalSecondsKey, ct).ConfigureAwait(false);
        var coRaw = await _settings.GetAsync(CommentReplyOncePerTargetKey, ct).ConfigureAwait(false);
        var ctRaw = await _settings.GetAsync(CommentTimeoutSecondsKey, ct).ConfigureAwait(false);

        var bootstrap = _bootstrap.Douyin;
        var bc = bootstrap.Comment;

        // 评论区回复：库里没有的键沿用启动配置（server.yaml 的 douyin.comment*，再没有就是默认值）
        var comment = bc with
        {
            WriteEnabled = cwRaw is null ? bc.WriteEnabled : IsTrue(cwRaw),
            NoticeEnabled = cnRaw is null ? bc.NoticeEnabled : IsTrue(cnRaw),
            NoticeAutoReplyEnabled = caRaw is null ? bc.NoticeAutoReplyEnabled : IsTrue(caRaw),
            ReplyPerDay = ParseInt(cdRaw, bc.ReplyPerDay),
            ReplyIntervalSeconds = ParseNonNegativeInt(ciRaw, bc.ReplyIntervalSeconds),
            ReplyOncePerTarget = coRaw is null ? bc.ReplyOncePerTarget : IsTrue(coRaw),
            TimeoutSeconds = ParseInt(ctRaw, bc.TimeoutSeconds),
        };

        // null = 从未配置（用启动配置兜底）；"" = 显式清除（不能再用启动配置复活）；
        // 非空 = 密文（解不开才退回启动配置，并告警）
        string? token;
        if (cipher is null)
        {
            token = bootstrap.Token;
        }
        else if (cipher.Length == 0)
        {
            token = null;
        }
        else
        {
            token = _protector.Unprotect(cipher);
            if (token is null)
            {
                _logger.Warning("抖音 token 解不开（主密钥可能已变更），回退到启动配置的值");
                token = bootstrap.Token;
            }
        }

        _current = new DouyinSnapshot(
            Enabled: enabledRaw is null ? bootstrap.Enabled : IsTrue(enabledRaw),
            Token: token,
            SendTimeoutMs: ParseInt(sendRaw, bootstrap.SendTimeoutMs),
            MaxTextLength: ParseInt(lengthRaw, bootstrap.MaxTextLength),
            QueryTimeoutMs: ParseInt(queryRaw, bootstrap.QueryTimeoutMs),
            Driver: ParseDriver(driverRaw, bootstrap.Driver))
        {
            Comment = comment,
        };

        _logger.Information(
            "抖音配置已加载：启用={Enabled} token={TokenState}",
            _current.Enabled ? "是" : "否",
            string.IsNullOrWhiteSpace(_current.Token) ? "未配置" : "已配置");

        _logger.Information("抖音底座驱动：{Driver}（{Meaning}）",
            _current.Driver,
            _current.Driver == DouyinDriver.Web ? "浏览器 / douyin-web-sidecar" : "douyin-im（旧底座，仅回退档位；sidecar 已从仓库移除）");

        _logger.Information(
            "抖音评论区配置：写={Write} 通知={Notice} 自动回={Auto} 日配额={PerDay} 间隔={Interval}s 同人一次={Once} 超时={Timeout}s",
            comment.WriteEnabled ? "开" : "关",
            comment.NoticeEnabled ? "开" : "关",
            comment.NoticeAutoReplyEnabled ? "开" : "关",
            comment.ReplyPerDay,
            comment.ReplyIntervalSeconds,
            comment.ReplyOncePerTarget ? "是" : "否",
            comment.TimeoutSeconds);
    }

    /// <summary>
    /// 把老的 <c>douyin.allowedSessions</c> 迁到 <c>access.douyin.whitelist</c>（一次性、幂等）。
    /// </summary>
    private async Task MigrateLegacyAllowedSessionsAsync(CancellationToken ct)
    {
        var legacy = await _settings.GetAsync(LegacyAllowedSessionsKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(legacy))
        {
            return;
        }

        var target = Access.AccessKeys.Whitelist(PlatformName);
        var existing = await _settings.GetAsync(target, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(existing))
        {
            await _settings.SetAsync(target, legacy, ct).ConfigureAwait(false);
            _logger.Information("已把抖音会话白名单迁移到人员与名单（access.douyin.whitelist）");
        }
        else
        {
            _logger.Warning("抖音老白名单与新名单同时存在，保留新名单（老的 douyin.allowedSessions 已忽略）");
        }

        // 清掉老键：避免下次启动再判断一次，也避免两处配置各说各话
        await _settings.SetAsync(LegacyAllowedSessionsKey, string.Empty, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 写入配置并立即生效。
    /// </summary>
    /// <param name="enabled">是否启用；<c>null</c> = 不改。</param>
    /// <param name="token">
    /// 新 token；<c>null</c> = 不改，<c>""</c> = 清除，其它 = 加密后覆盖。
    /// </param>
    /// <param name="sendTimeoutMs"><c>null</c> = 不改。</param>
    /// <param name="maxTextLength"><c>null</c> = 不改。</param>
    /// <param name="queryTimeoutMs"><c>null</c> = 不改。</param>
    /// <param name="driver">
    /// 底座驱动（<c>web</c> / <c>im</c>）；<c>null</c> = 不改，认不出的值抛 <see cref="ArgumentException"/>。
    /// </param>
    /// <param name="commentWriteEnabled">评论区回评论的写开关；<c>null</c> = 不改。</param>
    /// <param name="commentNoticeEnabled">是否记录评论区的 @ 通知；<c>null</c> = 不改。</param>
    /// <param name="commentNoticeAutoReplyEnabled">是否把评论区的 @ 投给 Agent 自动回；<c>null</c> = 不改。</param>
    /// <param name="commentReplyPerDay">评论回复的日配额；<c>null</c> = 不改。</param>
    /// <param name="commentReplyIntervalSeconds">两次评论回复的最小间隔（秒，0 = 不限）；<c>null</c> = 不改。</param>
    /// <param name="commentTimeoutSeconds">单次评论请求超时（秒，5~600）；<c>null</c> = 不改。</param>
    /// <param name="commentReplyOncePerTarget">同一个人是否只回一次；<c>null</c> = 不改。</param>
    /// <remarks>
    /// ⚠️ <paramref name="driver"/> 插在 <paramref name="ct"/> 之前（位置参数时代的老调用方会错位），
    /// 因此**调用点必须用具名参数** —— 见 <c>SaveDouyinAction</c>。
    /// </remarks>
    /// <param name="ct">取消令牌。</param>
    /// <returns>实际改动的键（供审计与回显）。</returns>
    public async Task<IReadOnlyList<string>> UpdateAsync(
        bool? enabled,
        string? token,
        int? sendTimeoutMs,
        int? maxTextLength,
        int? queryTimeoutMs,
        string? driver,
        bool? commentWriteEnabled = null,
        bool? commentNoticeEnabled = null,
        bool? commentNoticeAutoReplyEnabled = null,
        int? commentReplyPerDay = null,
        int? commentReplyIntervalSeconds = null,
        bool? commentReplyOncePerTarget = null,
        int? commentTimeoutSeconds = null,
        CancellationToken ct = default)
    {
        var changed = new List<string>();
        var current = _current;

        var nextEnabled = current.Enabled;
        if (enabled is { } e && e != current.Enabled)
        {
            await _settings.SetAsync(EnabledKey, e ? "1" : "0", ct).ConfigureAwait(false);
            nextEnabled = e;
            changed.Add("enabled");
        }

        var nextToken = current.Token;
        if (token is not null)
        {
            if (token.Length == 0)
            {
                await _settings.SetAsync(TokenCipherKey, string.Empty, ct).ConfigureAwait(false);
                nextToken = null;
                changed.Add("token(cleared)");
            }
            else
            {
                await _settings.SetAsync(TokenCipherKey, _protector.Protect(token), ct).ConfigureAwait(false);
                nextToken = token;
                changed.Add("token");
            }
        }

        var nextSend = current.SendTimeoutMs;
        if (sendTimeoutMs is { } s && s > 0 && s != current.SendTimeoutMs)
        {
            await _settings.SetAsync(SendTimeoutKey, s.ToString(), ct).ConfigureAwait(false);
            nextSend = s;
            changed.Add("sendTimeoutMs");
        }

        var nextLength = current.MaxTextLength;
        if (maxTextLength is { } l && l > 0 && l != current.MaxTextLength)
        {
            await _settings.SetAsync(MaxTextLengthKey, l.ToString(), ct).ConfigureAwait(false);
            nextLength = l;
            changed.Add("maxTextLength");
        }

        var nextQuery = current.QueryTimeoutMs;
        if (queryTimeoutMs is { } q && q > 0 && q != current.QueryTimeoutMs)
        {
            await _settings.SetAsync(QueryTimeoutKey, q.ToString(), ct).ConfigureAwait(false);
            nextQuery = q;
            changed.Add("queryTimeoutMs");
        }

        var nextDriver = current.Driver;
        if (driver is not null)
        {
            // 认不出的值**当场拒绝**：写进去只会让下一次握手莫名被拒，排查成本极高
            var normalized = DouyinDriver.Normalize(driver)
                ?? throw new ArgumentException($"未知的底座驱动：{driver}（只支持 web / im）。", nameof(driver));

            if (!string.Equals(normalized, current.Driver, StringComparison.Ordinal))
            {
                await _settings.SetAsync(DriverKey, normalized, ct).ConfigureAwait(false);
                nextDriver = normalized;
                changed.Add("driver");
            }
        }

        // ── 评论区回复（客户端可改，保存即生效）──
        var nextComment = current.Comment;

        if (commentWriteEnabled is { } cw && cw != nextComment.WriteEnabled)
        {
            await _settings.SetAsync(CommentWriteEnabledKey, cw ? "1" : "0", ct).ConfigureAwait(false);
            nextComment = nextComment with { WriteEnabled = cw };
            changed.Add("commentWriteEnabled");
        }

        if (commentNoticeEnabled is { } cn && cn != nextComment.NoticeEnabled)
        {
            await _settings.SetAsync(CommentNoticeEnabledKey, cn ? "1" : "0", ct).ConfigureAwait(false);
            nextComment = nextComment with { NoticeEnabled = cn };
            changed.Add("commentNoticeEnabled");
        }

        if (commentNoticeAutoReplyEnabled is { } ca && ca != nextComment.NoticeAutoReplyEnabled)
        {
            await _settings.SetAsync(CommentNoticeAutoReplyEnabledKey, ca ? "1" : "0", ct).ConfigureAwait(false);
            nextComment = nextComment with { NoticeAutoReplyEnabled = ca };
            changed.Add("commentNoticeAutoReplyEnabled");
        }

        if (commentReplyPerDay is { } cd && cd > 0 && cd != nextComment.ReplyPerDay)
        {
            await _settings.SetAsync(CommentReplyPerDayKey, cd.ToString(), ct).ConfigureAwait(false);
            nextComment = nextComment with { ReplyPerDay = cd };
            changed.Add("commentReplyPerDay");
        }

        if (commentReplyIntervalSeconds is { } ci && ci >= 0 && ci != nextComment.ReplyIntervalSeconds)
        {
            await _settings.SetAsync(CommentReplyIntervalSecondsKey, ci.ToString(), ct).ConfigureAwait(false);
            nextComment = nextComment with { ReplyIntervalSeconds = ci };
            changed.Add("commentReplyIntervalSeconds");
        }

        if (commentTimeoutSeconds is { } ctm && ctm >= 5 && ctm <= 600 && ctm != nextComment.TimeoutSeconds)
        {
            await _settings.SetAsync(CommentTimeoutSecondsKey, ctm.ToString(), ct).ConfigureAwait(false);
            nextComment = nextComment with { TimeoutSeconds = ctm };
            changed.Add("commentTimeoutSeconds");
        }

        if (commentReplyOncePerTarget is { } co && co != nextComment.ReplyOncePerTarget)
        {
            await _settings.SetAsync(CommentReplyOncePerTargetKey, co ? "1" : "0", ct).ConfigureAwait(false);
            nextComment = nextComment with { ReplyOncePerTarget = co };
            changed.Add("commentReplyOncePerTarget");
        }

        if (changed.Count == 0)
        {
            return changed;
        }

        _current = new DouyinSnapshot(nextEnabled, nextToken, nextSend, nextLength, nextQuery, nextDriver)
        {
            Comment = nextComment,
        };

        _logger.Information("抖音配置已更新：{Changed}", string.Join(",", changed));
        Changed?.Invoke();

        return changed;
    }

    private static bool IsTrue(string raw) => SettingsValue.IsTrue(raw);

    private static int ParseInt(string? raw, int fallback) =>
        int.TryParse(raw, out var value) && value > 0 ? value : fallback;

    private static int ParseNonNegativeInt(string? raw, int fallback) =>
        int.TryParse(raw, out var value) && value >= 0 ? value : fallback;

    /// <summary>
    /// 驱动解析：库里的值优先；认不出（老版本 / 手改错）就退回启动配置，
    /// **不猜** —— 猜错会让 sidecar 一直"连上了但不收发"，比报错更难查。
    /// </summary>
    private string ParseDriver(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DouyinDriver.Normalize(fallback) ?? DouyinDriver.Web;
        }

        var normalized = DouyinDriver.Normalize(raw);
        if (normalized is null)
        {
            _logger.Warning("抖音驱动配置 {Raw} 无法识别，回退到启动配置 {Fallback}", raw, fallback);
            return DouyinDriver.Normalize(fallback) ?? DouyinDriver.Web;
        }

        return normalized;
    }
}
