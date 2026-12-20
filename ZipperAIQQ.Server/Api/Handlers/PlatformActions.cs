using System.Text.Json;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Server.Mail;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Mails;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Api.Handlers;

/// <summary>
/// 「第三方平台接入」页的数据（决策七 / S3-F）。
/// </summary>
/// <remarks>
/// <para>
/// 页面要三样东西：**平台总览**（谁连着、selfId 是什么）、**邮件账号列表**、**抖音 sidecar 配置与状态**。
/// 邮件账号的增删改直接用既有的 <c>listMailAccounts</c> / <c>saveMailAccount</c> 等 action，
/// 这里不重复造一套（那会变成两份口径，改一处忘一处）。
/// </para>
/// <para>
/// <b>凭据一律不回显</b>：邮件只给 <c>hasSecret</c>，抖音只给 <c>tokenConfigured</c>。
/// </para>
/// </remarks>
public sealed class GetPlatformsAction : IApiAction
{
    private readonly IMessageChannel _channel;
    private readonly IChannelLogin _douyin;
    private readonly DouyinOptionsService _douyinOptions;
    private readonly IMailRepository _mailRepository;
    private readonly MailOptionsService _mailSwitch;
    private readonly IRuntimeSettingsStore _settings;

    public GetPlatformsAction(
        IMessageChannel channel,
        IChannelLogin douyin,
        DouyinOptionsService douyinOptions,
        IMailRepository mailRepository,
        MailOptionsService mailSwitch,
        IRuntimeSettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(douyin);
        ArgumentNullException.ThrowIfNull(douyinOptions);
        ArgumentNullException.ThrowIfNull(mailRepository);
        ArgumentNullException.ThrowIfNull(mailSwitch);
        ArgumentNullException.ThrowIfNull(settings);

        _channel = channel;
        _douyin = douyin;
        _douyinOptions = douyinOptions;
        _mailRepository = mailRepository;
        _mailSwitch = mailSwitch;
        _settings = settings;
    }

    public string Name => "getPlatforms";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var accounts = await _mailRepository.LoadAccountsAsync(ct).ConfigureAwait(false);
        var douyin = _douyinOptions.Current;

        // I-4：每个平台的主人也一起给（客户端「平台接入」页直接展示，不必再跳名单页）
        var owners = new Dictionary<string, (string? Id, string? Name)>(StringComparer.OrdinalIgnoreCase);
        foreach (var platform in _channel.Platforms)
        {
            owners[platform] = (
                await AccessSettings.GetOwnerAsync(_settings, platform, ct).ConfigureAwait(false),
                await AccessSettings.GetOwnerNameAsync(_settings, platform, ct).ConfigureAwait(false));
        }

        return new
        {
            platforms = _channel.Platforms
                .Select(platform => new
                {
                    id = platform,
                    label = LabelOf(platform),
                    // "连着"的判据：通道已经知道自己是谁（握手完成）。
                    // QQ 走 NapCat 的 lifecycle 事件、抖音走 hello 帧 —— 对上层是同一个含义。
                    connected = string.Equals(platform, DouyinChannel.PlatformName, StringComparison.OrdinalIgnoreCase)
                        ? _douyin.IsConnected
                        : !string.IsNullOrWhiteSpace(_channel.SelfIdFor(platform)),
                    selfId = _channel.SelfIdFor(platform),
                    enabled = !string.Equals(platform, DouyinChannel.PlatformName, StringComparison.OrdinalIgnoreCase)
                        || douyin.Enabled,
                    features = FeaturesOf(_channel.Capabilities),
                    ownerId = owners[platform].Id,
                    ownerName = owners[platform].Name,
                })
                .ToList(),

            mail = new
            {
                // 运行时真值（S3-F 补）：客户端改完开关马上就能看到效果
                enabled = _mailSwitch.Enabled,
                // 「汇总再经人格润色」的可选项（2026-10-28 用户要求）
                personaDigest = _mailSwitch.PersonaDigest,
                accounts = accounts
                    // 复用 MailViews：字段清单只维护一份（密文永不下发）
                    .Select(MailViews.Account)
                    .ToList(),
            },

            douyin = new
            {
                enabled = douyin.Enabled,
                connected = _douyin.IsConnected,
                selfId = _douyin.SelfId,
                tokenConfigured = !string.IsNullOrWhiteSpace(douyin.Token),
                // 会话白名单已并入「人员与名单」（access.douyin.whitelist），这里不再回传
                sendTimeoutMs = douyin.SendTimeoutMs,
                maxTextLength = douyin.MaxTextLength,
                queryTimeoutMs = douyin.QueryTimeoutMs,
                // 评论区回复（客户端可改）：开关 + 配额。以前只能在 server.yaml 里配，界面上根本没有入口
                comment = new
                {
                    writeEnabled = douyin.Comment.WriteEnabled,
                    noticeEnabled = douyin.Comment.NoticeEnabled,
                    noticeAutoReplyEnabled = douyin.Comment.NoticeAutoReplyEnabled,
                    replyPerDay = douyin.Comment.ReplyPerDay,
                    replyIntervalSeconds = douyin.Comment.ReplyIntervalSeconds,
                    replyOncePerTarget = douyin.Comment.ReplyOncePerTarget,
                    timeoutSeconds = douyin.Comment.TimeoutSeconds,
                },
                // sidecar 要连的端点：给客户端显示，便于用户对着配 sidecar
                endpoint = "/ws/channel",
                // 登录管理（2026-10-28）：online / waitingQr / loggedOut / error / unknown
                loginState = _douyin.LoginState,
                loginMessage = _douyin.LoginMessage,
                // 底座（2026-11-20 B1）：客户端要知道"现在用的是哪套底座、页面还好不好"
                driver = _douyin.Driver,
                driverRejectNote = _douyin.DriverRejectNote,
                browser = _douyin.BrowserState is { } state
                    ? new
                    {
                        page = state.Page,
                        memoryMb = state.MemoryMb,
                        lastAction = state.LastAction,
                        note = state.Note,
                    }
                    : null,
            },
        };
    }

    // 标签统一由 Contacts.PlatformLabels 提供（会话标题也用同一份，避免两处口径不一致）
    private static string LabelOf(string platform) => Contacts.PlatformLabels.Label(platform);

    private static List<string> FeaturesOf(ChannelCapabilities capabilities)
    {
        var features = new List<string>(4);
        if (capabilities.HasFlag(ChannelCapabilities.Text))
        {
            features.Add("text");
        }

        if (capabilities.HasFlag(ChannelCapabilities.Image))
        {
            features.Add("image");
        }

        if (capabilities.HasFlag(ChannelCapabilities.Mention))
        {
            features.Add("mention");
        }

        if (capabilities.HasFlag(ChannelCapabilities.Reply))
        {
            features.Add("reply");
        }

        return features;
    }
}

/// <summary>
/// 保存抖音 sidecar 配置（决策七）：写库 + 立即生效。
/// </summary>
/// <remarks>
/// payload：<c>{ "enabled": true, "token": "...", "allowedSessions": ["douyin:p*"], "sendTimeoutMs": 15000 }</c>。
/// <c>token</c> 缺省 = 不改；空串 = 清除；其它 = 加密覆盖。**响应永不回显 token**。
/// </remarks>
public sealed class SaveDouyinAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly DouyinOptionsService _options;
    private readonly DouyinChannel _channel;
    private readonly IConfigStore _configs;

    public SaveDouyinAction(DouyinOptionsService options, DouyinChannel channel, IConfigStore configs)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(configs);

        _options = options;
        _channel = channel;
        _configs = configs;
    }

    public string Name => "saveDouyin";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new ApiException(ApiResponse.BadRequest, "payload 必须是对象。");
        }

        bool? enabled = null;
        if (payload.TryGetProperty("enabled", out var enabledElement))
        {
            enabled = enabledElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ApiException(ApiResponse.BadRequest, "enabled 必须是布尔值。"),
            };
        }

        // token：null = 不改；"" = 清除；其它 = 覆盖（加密在服务里做）
        string? token = null;
        if (payload.TryGetProperty("token", out var tokenElement) && tokenElement.ValueKind != JsonValueKind.Null)
        {
            if (tokenElement.ValueKind != JsonValueKind.String)
            {
                throw new ApiException(ApiResponse.BadRequest, "token 必须是字符串。");
            }

            token = tokenElement.GetString()?.Trim() ?? string.Empty;
        }

        // 底座驱动（2026-11-20 B1）：web / im。认不出的值由服务层抛 ArgumentException → 400。
        string? driver = null;
        if (payload.TryGetProperty("driver", out var driverElement) && driverElement.ValueKind != JsonValueKind.Null)
        {
            if (driverElement.ValueKind != JsonValueKind.String)
            {
                throw new ApiException(ApiResponse.BadRequest, "driver 必须是字符串（web / im）。");
            }

            driver = driverElement.GetString()?.Trim() ?? string.Empty;
        }

        // 会话白名单不在这里改（2026-10-28）：统一走 setAccess 的 access.douyin.whitelist，
        // 配置入口在客户端「人员与名单」。老的 allowedSessions 入参**忽略**（不报错，兼容旧客户端）。
        // 评论区回复（客户端可改）：缺省 = 不改；给了非法类型直接 400，别静默吞掉
        var commentWriteEnabled = ReadOptionalBool(payload, "commentWriteEnabled");
        var commentNoticeEnabled = ReadOptionalBool(payload, "commentNoticeEnabled");
        var commentNoticeAutoReplyEnabled = ReadOptionalBool(payload, "commentNoticeAutoReplyEnabled");
        var commentReplyPerDay = ReadPositiveInt(payload, "commentReplyPerDay", max: 1000);
        var commentReplyIntervalSeconds = ReadNonNegativeInt(payload, "commentReplyIntervalSeconds", max: 86400);
        var commentReplyOncePerTarget = ReadOptionalBool(payload, "commentReplyOncePerTarget");
        var commentTimeoutSeconds = ReadNonNegativeInt(payload, "commentTimeoutSeconds", max: 600);
        if (commentTimeoutSeconds is { } to && to < 5)
        {
            throw new ApiException(ApiResponse.BadRequest, "commentTimeoutSeconds 必须在 5~600 之间。");
        }

        IReadOnlyList<string> changed;
        try
        {
            // 具名参数：UpdateAsync 里 driver 插在 ct 之前，位置传参一旦错位会静默写错键
            changed = await _options.UpdateAsync(
                enabled: enabled,
                token: token,
                sendTimeoutMs: ReadPositiveInt(payload, "sendTimeoutMs"),
                maxTextLength: ReadPositiveInt(payload, "maxTextLength"),
                queryTimeoutMs: ReadPositiveInt(payload, "queryTimeoutMs"),
                driver: driver,
                commentWriteEnabled: commentWriteEnabled,
                commentNoticeEnabled: commentNoticeEnabled,
                commentNoticeAutoReplyEnabled: commentNoticeAutoReplyEnabled,
                commentReplyPerDay: commentReplyPerDay,
                commentReplyIntervalSeconds: commentReplyIntervalSeconds,
                commentReplyOncePerTarget: commentReplyOncePerTarget,
                commentTimeoutSeconds: commentTimeoutSeconds,
                ct: ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            // 驱动值非法：明确 400 + 原因（别让用户以为"保存成功了但没生效"）
            throw new ApiException(ApiResponse.BadRequest, ex.Message);
        }

        if (changed.Count == 0)
        {
            // 值没变不算错：客户端原样再存一次不该报 400（与 setAccess 同口径）
            return new { saved = 0, skipped = true, changed, connected = _channel.IsConnected };
        }

        // 立刻把新参数推给通道：白名单 / 超时对**下一条**生效，不必重启
        _channel.UpdateOptions(_options.Current.ToOptions());

        await _configs
            .AppendAuditAsync("saveDouyin", Actor, string.Join(",", changed), ct)
            .ConfigureAwait(false);

        return new { saved = changed.Count, skipped = false, changed, connected = _channel.IsConnected };
    }

    /// <summary>可选的正整数；给了非正数就当没给（不让 0 把超时变成"立刻超时"）。</summary>
    private static int? ReadPositiveInt(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number) && number > 0)
        {
            return number;
        }

        throw new ApiException(ApiResponse.BadRequest, $"{name} 必须是正整数。");
    }

    /// <summary>可选的正整数（带上限）：给了非正数 / 超上限就 400（配额不能静默变回默认）。</summary>
    private static int? ReadPositiveInt(JsonElement payload, string name, int max)
    {
        var value = ReadPositiveInt(payload, name);
        if (value is { } v && v > max)
        {
            throw new ApiException(ApiResponse.BadRequest, $"{name} 不能大于 {max}。");
        }

        return value;
    }

    /// <summary>可选的非负整数（0 合法，带上限）；缺失 / null → <c>null</c>（= 不改）。</summary>
    private static int? ReadNonNegativeInt(JsonElement payload, string name, int max)
    {
        if (!payload.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number)
            && number >= 0 && number <= max)
        {
            return number;
        }

        throw new ApiException(ApiResponse.BadRequest, $"{name} 必须是 0~{max} 的整数。");
    }

    /// <summary>可选布尔字段：缺失 / null → <c>null</c>（= 不改）；给了非布尔 → 400。</summary>
    private static bool? ReadOptionalBool(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ApiException(ApiResponse.BadRequest, $"{name} 必须是布尔值。"),
        };
    }
}

/// <summary>
/// 邮件接入的运行时开关（S3-F 补 / 决策七）：客户端点一下就生效，不必重启。
/// </summary>
/// <remarks>
/// payload：<c>{ "enabled": true }</c>。
/// 关掉只是"不再连 IMAP、不再摘要转发"，**已收的邮件与账号配置都保留**。
/// </remarks>
public sealed class SaveMailAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly MailOptionsService _switch;
    private readonly IConfigStore _configs;

    public SaveMailAction(MailOptionsService switchService, IConfigStore configs)
    {
        ArgumentNullException.ThrowIfNull(switchService);
        ArgumentNullException.ThrowIfNull(configs);

        _switch = switchService;
        _configs = configs;
    }

    public string Name => "saveMail";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new ApiException(ApiResponse.BadRequest, "payload 必须是对象。");
        }

        // 两个开关都可选：只传要改的那个（客户端拨哪个就传哪个）
        var enabled = ReadOptionalBool(payload, "enabled");
        var personaDigest = ReadOptionalBool(payload, "personaDigest");

        if (enabled is null && personaDigest is null)
        {
            throw new ApiException(ApiResponse.BadRequest,
                "payload 需要 enabled 或 personaDigest（布尔值）。");
        }

        var changed = await _switch.SetAsync(enabled, personaDigest, ct).ConfigureAwait(false);

        if (changed.Count > 0)
        {
            await _configs
                .AppendAuditAsync("saveMail", Actor, string.Join(",", changed), ct)
                .ConfigureAwait(false);
        }

        // 值没变时 saved=0 + skipped=true（不算错，与 setAccess / saveDouyin 同口径）
        return new
        {
            enabled = _switch.Enabled,
            personaDigest = _switch.PersonaDigest,
            saved = changed.Count,
            skipped = changed.Count == 0,
            changed,
        };
    }

    /// <summary>可选布尔字段：缺失 / null → <c>null</c>（= 不改）；给了非布尔 → 400。</summary>
    private static bool? ReadOptionalBool(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ApiException(ApiResponse.BadRequest, $"{name} 必须是布尔值。"),
        };
    }
}

/// <summary>抖音登录状态（<c>getDouyinLogin</c>）：状态 + 二维码 + selfId。</summary>
/// <remarks>
/// 客户端用轮询拿它：点「登录」→ 每 2 秒取一次 → 二维码出来就显示 → <c>online</c> 就停。
/// 二维码只放内存，进程重启就没了（重新登录会再生成一张），不落库。
/// </remarks>
public sealed class GetDouyinLoginAction : IApiAction
{
    private readonly IChannelLogin _channel;

    public GetDouyinLoginAction(IChannelLogin channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
    }

    public string Name => "getDouyinLogin";

    public Task<object?> HandleAsync(JsonElement payload, CancellationToken ct) =>
        Task.FromResult<object?>(LoginPayload(_channel));

    /// <summary>
    /// 登录态响应体（<c>getDouyinLogin</c> / <c>startDouyinLogin</c> / <c>submitDouyinChallenge</c> 共用一个形状）。
    /// </summary>
    /// <remarks>
    /// 三处共用一份：客户端只维护一个 DTO，字段加减不会出现"某个 action 少一个字段"这种漂移
    /// （<c>saveDouyin</c> 的 <c>saved</c> 事故就是两边各写一套导致的）。
    /// </remarks>
    internal static object LoginPayload(IChannelLogin channel) => new
    {
        state = channel.LoginState,
        selfId = channel.SelfId,
        qrcodeBase64 = channel.LoginQrBase64,
        qrcodeAt = channel.LoginQrAt?.ToUnixTimeMilliseconds(),
        message = channel.LoginMessage,
        // 登录挑战（短信 / 滑块）：有新对象才有值，客户端据此弹输入框 / 拖滑块
        challenge = channel.Challenge is { } challenge
            ? new
            {
                kind = challenge.Kind,
                hint = challenge.Hint,
                bgBase64 = challenge.BgBase64,
                pieceBase64 = challenge.PieceBase64,
            }
            : null,
    };
}

/// <summary>让 sidecar 发起抖音登录（<c>startDouyinLogin</c>）。</summary>
public sealed class StartDouyinLoginAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly IChannelLogin _channel;
    private readonly IConfigStore _configs;

    public StartDouyinLoginAction(IChannelLogin channel, IConfigStore configs)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(configs);

        _channel = channel;
        _configs = configs;
    }

    public string Name => "startDouyinLogin";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        if (!_channel.IsConnected)
        {
            throw new ApiException(ApiResponse.BadRequest,
                "sidecar 还没连上来，无法发起登录；先把 sidecar 起起来（本页上方能看到状态）。");
        }

        await _channel.RequestLoginAsync(ct).ConfigureAwait(false);
        await _configs.AppendAuditAsync("startDouyinLogin", Actor, "start", ct).ConfigureAwait(false);

        return GetDouyinLoginAction.LoginPayload(_channel);
    }
}

/// <summary>退出抖音登录（<c>logoutDouyin</c>）：只清登录态，sidecar 继续跑。</summary>
public sealed class LogoutDouyinAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly IChannelLogin _channel;
    private readonly IConfigStore _configs;

    public LogoutDouyinAction(IChannelLogin channel, IConfigStore configs)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(configs);

        _channel = channel;
        _configs = configs;
    }

    public string Name => "logoutDouyin";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        if (!_channel.IsConnected)
        {
            throw new ApiException(ApiResponse.BadRequest,
                "sidecar 没连上来，无处下发退出命令；请先确认 sidecar 在运行。");
        }

        await _channel.LogoutAsync(ct).ConfigureAwait(false);
        await _configs.AppendAuditAsync("logoutDouyin", Actor, "logout", ct).ConfigureAwait(false);

        return new { state = _channel.LoginState, loggedOut = true };
    }
}

/// <summary>
/// 回填抖音登录挑战（<c>submitDouyinChallenge</c>）：短信验证码 / 滑块偏移。
/// </summary>
/// <remarks>
/// payload：<c>{ "kind": "sms"|"slider", "value": "123456"|"128" }</c>。
/// 响应形状与 <c>getDouyinLogin</c> 完全一致 —— 客户端提交后直接拿新状态刷新界面，
/// 不必再单独轮询一次。
/// </remarks>
public sealed class SubmitDouyinChallengeAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly IChannelLogin _channel;
    private readonly IConfigStore _configs;

    public SubmitDouyinChallengeAction(IChannelLogin channel, IConfigStore configs)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(configs);

        _channel = channel;
        _configs = configs;
    }

    public string Name => "submitDouyinChallenge";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new ApiException(ApiResponse.BadRequest, "payload 必须是对象。");
        }

        var kind = payload.TryGetProperty("kind", out var kindElement)
            && kindElement.ValueKind == JsonValueKind.String
                ? kindElement.GetString()?.Trim()
                : null;

        var value = payload.TryGetProperty("value", out var valueElement)
            && valueElement.ValueKind == JsonValueKind.String
                ? valueElement.GetString()?.Trim()
                : null;

        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(value))
        {
            throw new ApiException(ApiResponse.BadRequest, "需要 kind（sms / slider）与 value。");
        }

        if (!DouyinChallengeKind.IsKnown(kind))
        {
            throw new ApiException(ApiResponse.BadRequest, $"不支持的挑战类型：{kind}（只支持 sms / slider）。");
        }

        try
        {
            await _channel.SubmitChallengeAsync(kind, value, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ChannelUnavailableException)
        {
            // 「没连上」「没有待回填的挑战」：都是用户能自己处理的，给 400 + 原因
            throw new ApiException(ApiResponse.BadRequest, ex.Message);
        }

        await _configs.AppendAuditAsync("submitDouyinChallenge", Actor, kind, ct).ConfigureAwait(false);

        return GetDouyinLoginAction.LoginPayload(_channel);
    }
}
