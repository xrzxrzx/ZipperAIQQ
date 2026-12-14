using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// QQ 官方机器人通道（群 + 单聊，v2 API + 官方网关）。
/// </summary>
/// <remarks>
/// <para>
/// 平台标识 <see cref="PlatformName"/> = <c>qqbot</c>，与 NapCat 的 <c>qq</c> **并存不冲突**：
/// 两者是两套平台语义（openid vs QQ 号），会话 ID、名单、主人全都不通用。
/// </para>
/// <para>
/// 能力声明：<c>Text | Image | Markdown | Reply | Mention</c>，但
/// <b><see cref="ChannelCapabilities.Mention"/> 以 <see cref="ChannelCapabilities.Markdown"/> 为前提</b>
/// —— 实测 @ 单个成员只在 <c>msg_type=2</c>（markdown）里生效。
/// </para>
/// <para>
/// 官方平台**没有**的能力（好友列表 / 群列表 / 群成员 / 戳一戳 / 改签名 / 通用 API）一律
/// <see cref="NotSupportedException"/> + 中文原因，**绝不返回假成功**。
/// </para>
/// </remarks>
public sealed class QqBotChannel : IMessageChannel, IContactDirectory, IRecoverableChannel, IAsyncDisposable
{
    /// <summary>平台标识（与 <see cref="ChatRef.Platform"/> 对应）。</summary>
    public const string PlatformName = "qqbot";

    /// <summary>
    /// 被动回复窗口（保守取 5 分钟）。
    /// </summary>
    /// <remarks>
    /// 官方文档同一页写了 5 分钟与 60 分钟两种，实测没测（U-3）。保守侧取 5 分钟：
    /// 超出就退化成主动消息，而不是发出去等一个 <c>40034005</c>。
    /// </remarks>
    private static readonly TimeSpan PassiveWindowLifetime = TimeSpan.FromMinutes(5);

    /// <summary>去重容量（消息 id LRU）。</summary>
    private const int DedupeCapacity = 512;

    private readonly QqBotOptions _options;
    private readonly IClientTransport _transport;
    private readonly IQqBotApiClient _api;
    private readonly QqBotMediaUploader _uploader;
    private readonly QqBotGatewaySession _gateway;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    private readonly System.Threading.Channels.Channel<InboundEvent> _queue =
        System.Threading.Channels.Channel.CreateUnbounded<InboundEvent>(
            new System.Threading.Channels.UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });

    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly object _dedupeGate = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();

    private readonly object _passiveGate = new();
    private readonly Dictionary<string, PassiveWindow> _passive = new(StringComparer.Ordinal);

    /// <summary>
    /// 机器人在各群的 <c>member_openid</c>（来自 <c>bot_state</c>）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 这两个用途都**不涉及入站 @ 判定**（P0-1，见 <see cref="OnDispatch"/>）：
    /// <list type="number">
    ///   <item>自激过滤：判断入站消息的 <c>author.member_openid</c> 是不是机器人自己；</item>
    ///   <item>出站 @：<c>&lt;qqbot-at-user id="…"/&gt;</c> 的 <c>id</c> 填的是 **member_openid**（群内身份）。</item>
    /// </list>
    /// 入站 <see cref="MentionSegment"/> 里放的必须是 <see cref="SelfId"/>（READY 的 <c>user.id</c>）——
    /// 两者**不是同一个值**，混用会让该群的 @ 静默失效。
    /// </remarks>
    private readonly ConcurrentDictionary<string, string> _selfMemberOpenIds = new(StringComparer.Ordinal);

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private string? _selfId;

    /// <summary>本次进程内是否**成功连过**网关（决定重连时值不值得先试 Resume）。</summary>
    private volatile bool _everConnected;

    private int _disposed;

    public QqBotChannel(
        QqBotOptions options,
        IClientTransport transport,
        IQqBotTokenSource auth,
        IQqBotApiClient api,
        QqBotMediaUploader uploader,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(uploader);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _transport = transport;
        _api = api;
        _uploader = uploader;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;

        _gateway = new QqBotGatewaySession(transport, auth, options, logger, PlatformName);
        _gateway.Ready += OnReady;
        _gateway.Dispatch += OnDispatch;
    }

    /// <inheritdoc />
    public string Platform => PlatformName;

    /// <summary>
    /// 机器人**全局账号**（READY 的 <c>user.id</c>）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 与 <c>bot_state.member_openid</c>（群内身份）**不是同一个值**，别混用。三个 id 的分工：
    /// <list type="table">
    ///   <item><term><c>user.id</c>（= 本属性）</term><description>编排层的 <c>selfId</c>；
    ///        入站 @ 判定（<see cref="MentionSegment"/>.UserId）**只能**是它</description></item>
    ///   <item><term><c>member_openid</c></term><description>机器人在**某个群**里的身份；
    ///        只用于<b>出站 @</b>（<c>&lt;qqbot-at-user id="…"/&gt;</c>）与自激过滤</description></item>
    ///   <item><term><c>group_openid</c> / <c>user_openid</c></term><description>会话 ID（发送目标）</description></item>
    /// </list>
    /// </remarks>
    public string? SelfId => _selfId;

    /// <inheritdoc />
    public event Action<string>? SelfIdChanged;

    /// <summary>
    /// 能力：文本 / 图片 / markdown / 引用 / @。
    /// </summary>
    /// <remarks><c>Mention</c> 依赖 <c>Markdown</c>（纯文本里 @ 标签不解析，实测）。</remarks>
    public ChannelCapabilities Capabilities =>
        ChannelCapabilities.Text
        | ChannelCapabilities.Image
        | ChannelCapabilities.Markdown
        | ChannelCapabilities.Reply
        | ChannelCapabilities.Mention;

    /// <inheritdoc />
    public bool IsConnected => _gateway.IsConnected;

    /// <summary>
    /// 启动网关连接循环（**不阻塞**：连不上由循环自己退避重试）。
    /// </summary>
    /// <remarks>幂等：已在跑就直接返回。</remarks>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loopTask is { IsCompleted: false })
            {
                return;
            }

            if (!_options.IsConfigured)
            {
                throw new InvalidOperationException(
                    "QQ 官方通道缺少 appId / appSecret（ZIPPER_QQBOT_APPID / ZIPPER_QQBOT_SECRET），无法启动。");
            }

            _loopCts?.Dispose();
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;

            _loopTask = Task.Run(() => GatewayLoopAsync(token), CancellationToken.None);
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var evt in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// 发送一条消息。
    /// </summary>
    /// <remarks>
    /// <para>分流规则（同一批片段可能拆成多条消息，因为官方的 <c>msg_type</c> 是互斥的）：</para>
    /// <list type="number">
    ///   <item>有 <see cref="MentionSegment"/>（或文本里已带 @ 标签）→ <c>msg_type=2</c> markdown（@ 只在 md 里生效）；</item>
    ///   <item>有 <see cref="MarkdownSegment"/> → 同样 <c>msg_type=2</c>（G8：纯排版内容也要渲染，
    ///         否则 <c>**状态**</c> 会字面显示星号）；</item>
    ///   <item>纯文本 → <c>msg_type=0</c>（顺带剥掉 @ 标签，纯文本里它是废字符）；</item>
    ///   <item>图片 → 先转存换 <c>file_info</c>，再 <c>msg_type=7</c>（一条一个，文本单独发）。</item>
    /// </list>
    /// <para>
    /// 「被动回复」靠**入站消息 id**（<c>msg_id</c>）+ 递增 <c>msg_seq</c>；
    /// 该会话最近 5 分钟内收到过消息才算被动，否则退化成主动消息（<c>40034105</c> 会如实抛出）。
    /// </para>
    /// </remarks>
    public async Task SendAsync(OutgoingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!string.Equals(message.Chat.Platform, PlatformName, StringComparison.OrdinalIgnoreCase))
        {
            throw new TargetInvalidException(
                PlatformName, $"会话平台是 {message.Chat.Platform}，不是 {PlatformName}");
        }

        if (string.IsNullOrWhiteSpace(message.Chat.Id))
        {
            throw new TargetInvalidException(PlatformName, "会话 ID 为空，无法发送。");
        }

        var isGroup = message.Chat.Type == ChatType.Group;
        var openId = message.Chat.Id;

        var referenceId = message.ReplyToMessageId
            ?? message.Segments.OfType<ReplySegment>().LastOrDefault()?.MessageId;

        var textSegments = message.Segments
            .Where(s => s is TextSegment or MentionSegment or MarkdownSegment)
            .ToList();

        var images = message.Segments.OfType<ImageSegment>().ToList();

        if (textSegments.Count == 0 && images.Count == 0)
        {
            throw new ContentInvalidException(
                PlatformName, $"消息里没有可发送的内容（片段类型：{Describe(message.Segments)}）。");
        }

        var window = TakePassiveWindow(message.Chat.SessionId);

        if (textSegments.Count > 0)
        {
            var asMarkdown = QqBotMessageComposer.HasMarkdown(textSegments)
                || QqBotMessageComposer.HasMention(textSegments)
                || QqBotMessageComposer.HasRawAtTag(textSegments);

            JsonObject body;

            if (asMarkdown)
            {
                var markdown = QqBotMessageComposer.ComposeMarkdown(textSegments);
                if (string.IsNullOrWhiteSpace(markdown))
                {
                    throw new ContentInvalidException(
                        PlatformName, "markdown 内容为空（@ 片段缺少 id，或 markdown 段是空白？）。");
                }

                body = QqBotMessageComposer.MarkdownBody(markdown, window?.MessageId, NextSeq(window));
            }
            else
            {
                var plain = QqBotMessageComposer.ComposePlainText(textSegments);
                if (string.IsNullOrWhiteSpace(plain))
                {
                    throw new ContentInvalidException(PlatformName, "文本内容为空，无法发送。");
                }

                body = QqBotMessageComposer.TextBody(plain, window?.MessageId, NextSeq(window));
            }

            AttachReference(body, referenceId);
            await _api.SendMessageAsync(isGroup, openId, body, ct).ConfigureAwait(false);
        }

        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image.Url))
            {
                // 官方只接受"公网 URL 转存"，FileId 在 qqbot 上没有意义
                throw new ContentInvalidException(
                    PlatformName, "图片缺少可上传的公网 URL（官方平台要求 URL 转存，不支持 file_id）。");
            }

            var fileInfo = await _uploader
                .EnsureFileInfoAsync(isGroup, openId, QqBotMediaUploader.FileTypeImage, image.Url, ct)
                .ConfigureAwait(false);

            var body = QqBotMessageComposer.MediaBody(fileInfo, window?.MessageId, NextSeq(window));
            AttachReference(body, referenceId);

            await _api.SendMessageAsync(isGroup, openId, body, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 挂引用：锚点必须是 <c>REFIDX_…</c>，不是就**跳过引用**（记 Debug）。
    /// </summary>
    /// <remarks>
    /// 以前这里抛裸 <see cref="ArgumentException"/> —— 它不在 <see cref="SendFailureClassifier"/> 的认识范围内，
    /// 会被判成 <c>FailureKind.Unknown</c>，上层既不知道该重试还是该停手。
    /// 引用只是"锦上添花"：挂不上就不挂，正文照发（用户能看到消息，比抛一个没人认识的异常好）。
    /// </remarks>
    private void AttachReference(JsonObject body, string? referenceId)
    {
        if (QqBotMessageComposer.TryAttachReference(body, referenceId))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(referenceId))
        {
            _logger.Debug(
                "引用锚点不是 REFIDX_ 开头（{ReferenceId}），这条消息跳过引用照样发出",
                Truncate(referenceId));
        }
    }

    // ─────────────────────────── IContactDirectory ───────────────────────────

    /// <inheritdoc />
    /// <remarks>官方平台**没有好友列表**（6 条路径实测全 404，只有 FRIEND_ADD/DEL 事件）。</remarks>
    public Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default) =>
        throw new NotSupportedException(
            "QQ 官方平台无好友列表接口（实测 /v2/friends 等 6 条路径全 404），只有 FRIEND_ADD / FRIEND_DEL 事件。");

    /// <inheritdoc />
    /// <remarks>官方平台**没有群列表**接口（只有已知 group_openid 才能查单个群信息）。</remarks>
    public Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default) =>
        throw new NotSupportedException(
            "QQ 官方平台无群列表接口：只能对已知 group_openid 查群信息（GET /v2/groups/{id}/info）。");

    /// <inheritdoc />
    public async Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        var dto = await _api.GetGroupInfoAsync(groupId, ct).ConfigureAwait(false);
        if (dto is null)
        {
            return null;
        }

        // 顺手更新"机器人在该群的身份"（自激过滤要用），失败不影响群信息本身
        await TryRefreshSelfMemberAsync(groupId, ct).ConfigureAwait(false);

        return new GroupInfo(
            GroupId: string.IsNullOrWhiteSpace(dto.GroupOpenId) ? groupId : dto.GroupOpenId!,
            Name: string.IsNullOrWhiteSpace(dto.GroupName) ? groupId : dto.GroupName!,
            MemberCount: dto.GroupMemberNum,
            // 官方群信息里没有"人数上限"字段 —— 0 表示未知，不编一个数
            MaxMemberCount: 0);
    }

    /// <inheritdoc />
    /// <remarks>群成员列表实测 400 不可用（单个成员 / 黑名单同样不可用）。</remarks>
    public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
        string groupId, CancellationToken ct = default) =>
        throw new NotSupportedException(
            "QQ 官方平台无群成员列表接口（实测 /v2/groups/{id}/members 返回 400）；放行清单需手工维护。");

    /// <inheritdoc />
    /// <remarks>官方没有"改签名"这个概念。</remarks>
    public Task SetSignatureAsync(string text, CancellationToken ct = default) =>
        throw new NotSupportedException("QQ 官方机器人平台不支持改个性签名（该能力仅 OneBot / NapCat 有）。");

    /// <inheritdoc />
    /// <remarks>官方没有"戳一戳"能力，也没有对应事件。</remarks>
    public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
        throw new NotSupportedException("QQ 官方机器人平台不支持戳一戳（该能力仅 OneBot / NapCat 有）。");

    /// <inheritdoc />
    /// <remarks>
    /// 官方的接口是**固定的 REST 资源**，没有 <c>call_api(action, params)</c> 这种通用入口；
    /// 硬造一个只会把平台概念漏到上层（违反接缝 B）。
    /// </remarks>
    public Task<JsonNode?> InvokeApiAsync(
        string action, JsonObject? parameters, CancellationToken ct = default) =>
        throw new NotSupportedException(
            "QQ 官方平台没有通用 API 入口（无 call_api 概念）；需要的数据请用具体的只读方法查询。");

    // ─────────────────────────── 只读扩展 ───────────────────────────

    /// <summary>
    /// 群机器人状态（<c>bot_state</c>）：机器人在该群的身份 / 主动消息开关 / 全量接收设置。
    /// </summary>
    /// <remarks>
    /// <para>三个判断一次拿到，是"主动消息先查后发"与"全量开关可校验"的落点（B4 会用）。</para>
    /// <para>
    /// ⚠️ 顺手把 <c>member_openid</c> 缓存起来的用途只有两个：出站 @ 与自激过滤。
    /// 它**不进**入站 <see cref="MentionSegment"/>（P0-1：那会让该群的 @ 判定从此失效）。
    /// </para>
    /// </remarks>
    public async Task<QqBotBotStateDto?> GetBotStateAsync(string groupId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        var dto = await _api.GetBotStateAsync(groupId, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(dto?.MemberOpenId))
        {
            _selfMemberOpenIds[groupId] = dto!.MemberOpenId!;
        }

        return dto;
    }

    /// <summary>单个用户的公开信息（<c>username</c> / <c>avatar</c> / 主动消息开关）。</summary>
    public Task<QqBotUserInfoDto?> GetUserInfoAsync(string userOpenId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userOpenId);
        return _api.GetUserInfoAsync(userOpenId, ct);
    }

    // ─────────────────────────── IRecoverableChannel ───────────────────────────

    /// <summary>
    /// 恢复一次：循环还在跑就只报告状态；已停下则重新拉起。
    /// </summary>
    /// <remarks>退避等待不在这里做（<see cref="ReconnectPolicy"/> 的事，Supervisor 统一调）。</remarks>
    public async Task<bool> TryRecoverAsync(CancellationToken ct)
    {
        if (IsConnected)
        {
            return true;
        }

        if (_loopTask is { IsCompleted: false })
        {
            // 连接循环自己正在重试 —— 再叫一次 StartAsync 只会多一条连接
            return false;
        }

        await StartAsync(ct).ConfigureAwait(false);
        return IsConnected;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // 幂等：通道可能被容器释放一次、又被外层 using / 测试再释放一次；
        // 下面会连带释放**外部注入**的传输层，重入就会双重释放。
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _loopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经释放
        }

        var loop = _loopTask;
        _loopTask = null;

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
        }

        await _gateway.StopAsync().ConfigureAwait(false);

        _gateway.Ready -= OnReady;
        _gateway.Dispatch -= OnDispatch;

        _loopCts?.Dispose();
        _startGate.Dispose();

        // ⚠️ 所有权约定：传输层是**构造时从外部注入的实例**（服务端注册里是 new ClientTransport(logger)，
        //    没有进 DI 容器 —— 容器不会替它收尸），所以**由本通道负责释放**。
        //    谁想把这个实例复用给第二个通道，必须先改这里，否则会双重释放（socket 已被置空）。
        //    接口已保证可异步释放（IWebSocketTransport : IAsyncDisposable），不需要再判 IDisposable。
        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 收尸失败不该把停机流程搅黄（socket 可能已被对端 / Reset 弄坏）
            _logger.Debug(ex, "释放 QQ 官方通道的传输层时出错");
        }
    }

    // ─────────────────────────── 内部 ───────────────────────────

    private async Task GatewayLoopAsync(CancellationToken ct)
    {
        var policy = ReconnectPolicy.Default;
        var attempt = 0;

        // 上一次尝试 Resume 被证明无效（超时 / 连接又断了）→ 这一次改回 Identify，
        // 不拿着过期会话反复撞（平台会一直回 op=9）。
        var resumeBlocked = false;

        while (!ct.IsCancellationRequested)
        {
            // 只有"上一次真的连上过、手里有会话凭据、且这个网关没被证明不认 Resume"才有资格试 Resume。
            //
            // ⚠️ 最后那条判据来自真机代价：v0.7.0 上线后 13 小时（2026-12-14 生产日志）平台发 op=7
            //    22 次、Resume 成功 0 次 —— 这个网关根本不回 op=6。既然头一次就已经证实它不说话，
            //    后续重连就直接 Identify，连网关会话里那 2 秒的探测窗口都不必花。
            //    resumeBlocked 是另一回事（"会话没接上，下次换路"），语义不同，别合并。
            var preferResume = _everConnected
                && !resumeBlocked
                && !_gateway.ResumeUnsupported
                && _gateway.SessionId is not null;

            try
            {
                await ConnectOnceAsync(ct, preferResume).ConfigureAwait(false);

                _everConnected = true;
                resumeBlocked = false;
                attempt = 0;

                _logger.Information(
                    "QQ 官方通道已连接（{Platform}，自报 {SelfId}）", PlatformName, _selfId ?? "未知");

                // 接收由传输层自己的循环负责；这里只等它结束
                await _transport.Completion.WaitAsync(ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    break;
                }

                if (_gateway.WasReconnectRequested)
                {
                    // 平台会话轮换（op=7）：正常事件，不是故障 —— 降级成 Information
                    _logger.Information("平台要求重连，网关连接已结束，准备恢复会话");
                }
                else
                {
                    _logger.Warning("QQ 官方网关连接意外结束，准备退避重连");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                resumeBlocked = preferResume;
                _logger.Error(ex, "QQ 官方网关连接失败（第 {Attempt} 次）", attempt + 1);
            }
            finally
            {
                await _gateway.StopAsync().ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            attempt++;

            try
            {
                await Task.Delay(policy.DelayFor(attempt), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ConnectOnceAsync(CancellationToken ct, bool preferResume)
    {
        var uri = await ResolveWebSocketUrlAsync(ct).ConfigureAwait(false);

        if (_transport is IResettableTransport resettable)
        {
            await resettable.ResetAsync(ct).ConfigureAwait(false);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.ConnectTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        await _gateway.ConnectAsync(uri, linked.Token, preferResume).ConfigureAwait(false);
    }

    private async Task<Uri> ResolveWebSocketUrlAsync(CancellationToken ct)
    {
        var raw = _options.WebSocketUrl;

        if (string.IsNullOrWhiteSpace(raw))
        {
            var gateway = await _api.GetGatewayAsync(ct).ConfigureAwait(false);
            raw = gateway.Url;

            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ChannelUnavailableException(
                    PlatformName, "GET /gateway/bot 没有返回 url，且 qqbot.wsUrl 也没配。");
            }

            _logger.Information("网关地址取自 /gateway/bot：{Url}", raw);
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss"))
        {
            throw new ChannelUnavailableException(PlatformName, $"网关地址不是 ws/wss：{raw}");
        }

        return uri;
    }

    private void OnReady(string selfId)
    {
        if (string.Equals(_selfId, selfId, StringComparison.Ordinal))
        {
            return;
        }

        _selfId = selfId;
        _logger.Information("QQ 官方机器人已就绪：{SelfId}", selfId);
        SelfIdChanged?.Invoke(selfId);
    }

    private void OnDispatch(string type, JsonObject data)
    {
        var groupId = QqBotJson.ReadOptional(data, "group_openid")
            ?? QqBotJson.ReadOptional(data, "group_id");

        string? groupSelfOpenId = null;
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            _selfMemberOpenIds.TryGetValue(groupId, out groupSelfOpenId);
        }

        // ⚠️ P0-1（修过的坑，别改回去）：入站 @ 判定用的 id **恒为 _selfId**（READY 的 user.id），
        //    绝不能在有 bot_state 缓存时换成 member_openid：
        //    · 编排层比对的是 Router.ResolveSelfId → _channel.SelfIdFor("qqbot") → 本类的 SelfId；
        //    · GROUP_AT_MESSAGE_CREATE 这个**事件类型本身**就代表"在群里 @ 了我"，
        //      所以这里只需要一个与 selfId 同源的标记，不需要真的去解出"谁被 @"；
        //    · member_openid（32 位 hex）≠ user.id（17 位十进制），一旦换用，
        //      该群第一次被主动推送（定时任务/告警/邮件都会走 GetBotStateAsync 缓存）之后，
        //      MentionSegment.UserId ≠ selfId → mention 模式不回、/status /help 全部静默失效。
        //    两个 id 的分工见 SelfId 的注释：入站判定用 user.id，出站 @ 用 member_openid。
        var evt = QqBotEventMapper.MapDispatch(
            type, data, PlatformName, _selfId);

        if (evt is null)
        {
            return;
        }

        // 更硬的一道自激判据：作者就是机器人在该群的 member_openid（实测平台不推自己的消息，
        // 但"不推"是观察不是契约）。没有 bot_state 时拿不到这个值，就只靠 author.bot 判。
        if (evt is IncomingMessage message
            && !string.IsNullOrWhiteSpace(groupSelfOpenId)
            && string.Equals(message.Sender.UserId, groupSelfOpenId, StringComparison.Ordinal))
        {
            _logger.Debug("丢弃自激消息（作者是机器人在该群的身份）");
            return;
        }

        if (evt is IncomingMessage incoming && IsDuplicate(incoming))
        {
            return;
        }

        if (evt is IncomingMessage accepted && !string.IsNullOrWhiteSpace(accepted.EventId))
        {
            RememberPassive(accepted.Chat.SessionId, accepted.EventId!);
        }

        if (!_queue.Writer.TryWrite(evt))
        {
            _logger.Warning("QQ 官方通道的入站队列已关闭，丢弃一条 {Type} 事件", type);
        }
    }

    private bool IsDuplicate(IncomingMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.EventId))
        {
            return false;
        }

        lock (_dedupeGate)
        {
            if (!_seen.Add(message.EventId!))
            {
                return true;
            }

            _seenOrder.Enqueue(message.EventId!);
            while (_seenOrder.Count > DedupeCapacity)
            {
                _seen.Remove(_seenOrder.Dequeue());
            }

            return false;
        }
    }

    private void RememberPassive(string sessionId, string messageId)
    {
        lock (_passiveGate)
        {
            _passive[sessionId] = new PassiveWindow(messageId, _time.GetUtcNow());

            if (_passive.Count > DedupeCapacity)
            {
                var now = _time.GetUtcNow();
                foreach (var (key, window) in _passive)
                {
                    if (now - window.SeenAt > PassiveWindowLifetime)
                    {
                        _passive.Remove(key);
                    }
                }
            }
        }
    }

    private PassiveWindow? TakePassiveWindow(string sessionId)
    {
        lock (_passiveGate)
        {
            if (!_passive.TryGetValue(sessionId, out var window))
            {
                return null;
            }

            if (_time.GetUtcNow() - window.SeenAt > PassiveWindowLifetime)
            {
                _passive.Remove(sessionId);
                return null;
            }

            return window;
        }
    }

    private static int NextSeq(PassiveWindow? window)
    {
        if (window is null)
        {
            return 0;
        }

        lock (window)
        {
            window.Seq++;
            return window.Seq;
        }
    }

    private async Task TryRefreshSelfMemberAsync(string groupId, CancellationToken ct)
    {
        try
        {
            var state = await _api.GetBotStateAsync(groupId, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(state?.MemberOpenId))
            {
                _selfMemberOpenIds[groupId] = state!.MemberOpenId!;
            }
        }
        catch (Exception ex)
        {
            // 查不到只影响自激过滤的"硬判据"，不该让群信息查询失败
            _logger.Debug(ex, "查询 bot_state 失败（群 {GroupId}），自激过滤退回 author.bot 判据", groupId);
        }
    }

    private static string Describe(IReadOnlyList<MessageSegment> segments) =>
        segments.Count == 0
            ? "空"
            : string.Join(" / ", segments.Select(s => s.GetType().Name));

    /// <summary>日志里的 id 只留头部（REFIDX 很长，整条打出来只会把日志刷满）。</summary>
    private static string Truncate(string value) =>
        value.Length <= 24 ? value : value[..24] + "…";

    /// <summary>
    /// 一次被动回复窗口：入站消息 id + 已经用掉的 <c>msg_seq</c>。
    /// </summary>
    /// <remarks>
    /// 官方要求「相同 <c>msg_id</c> 的多次回复用递增 <c>msg_seq</c>」；
    /// 相同 <c>(msg_id, msg_seq)</c> 重复发会被去重并回 <c>40054005</c>。
    /// </remarks>
    private sealed class PassiveWindow(string messageId, DateTimeOffset seenAt)
    {
        public string MessageId { get; } = messageId;

        public DateTimeOffset SeenAt { get; } = seenAt;

        public int Seq { get; set; }
    }
}
