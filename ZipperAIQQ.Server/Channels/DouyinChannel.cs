using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Serilog;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Audio;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Server.Channels;

/// <summary>
/// 抖音通道：sidecar 通过 <c>/ws/channel</c> 连入，本类负责协议收发与入站分发。
/// </summary>
/// <remarks>
/// <para>
/// <b>职责边界</b>（设计 §2.3）：只做「帧 ↔ 平台无关模型」的翻译与连接管理。
/// **不落库、不去重** —— 去重靠 <c>Messages</c> 的唯一索引 + 路由层预检（设计 §3.4）：
/// 通道层做去重会多一份状态要维护（重启就丢），且和唯一索引的口径可能不一致。
/// </para>
/// <para>
/// <b>连接可替换</b>：sidecar 重连时新连接替换旧连接，<see cref="ReceiveAsync"/> 不中断 ——
/// 事件先进进程内缓冲通道，消费方（<see cref="CompositeMessageChannel"/> → <c>MessageRouter</c>）
/// 看不到连接抖动。
/// </para>
/// <para>
/// <b>失败要响</b>：<see cref="SendAsync"/> 超时 / 未连接 / sidecar 报错一律抛异常，
/// 由上层转成「回填给模型的失败原因」（FR-2.3）。静默吞掉会让模型以为发出去了。
/// </para>
/// </remarks>
public sealed class DouyinChannel
    : IMessageChannel, IContactDirectory, IChannelLogin, ISendNoticeSink, IAsyncDisposable, IRecoverableChannel,
      Media.IDouyinMediaSource, Douyin.IDouyinCommentSource, ISidecarLiveness
{
    /// <summary>平台标识，与 <see cref="ChatRef.Platform"/>、<c>session</c> 前缀一致。</summary>
    public const string PlatformName = "douyin";

    /// <summary>缺 uid 时的占位（与 <c>DouyinProtocol.UnknownUser</c> 同一个口径）。</summary>
    private const string UnknownUser = "unknown";

    /// <summary>等旧接收循环收尾的上限：换连接/停服不能因为一条倔强的连接而挂住。</summary>
    private static readonly TimeSpan ReceiveLoopExitTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 媒体请求的等待宽限（毫秒）。
    /// </summary>
    /// <remarks>
    /// sidecar 那边的 `timeoutMs` 管的是它自己的动作（下载 + 解码）；
    /// 服务端只多等一点点 —— 两边用同一个数字时，服务端几乎必然先超时，
    /// 而 sidecar 随后还会把 result 发回来，落进「无人等待的 result」被丢掉（白烧一次下载）。
    /// </remarks>
    private const int MediaGraceMs = 15_000;

    /// <summary>
    /// 单条语音转写的**墙上时间上限**（毫秒）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么通道层还要设一道上限：接收循环对同一条连接是**串行**的，
    /// 一次等不回来的转写会把这条连接上后续所有入站消息一起堵住 ——
    /// 而 ASR 客户端内部的 HTTP 超时取的是 <c>AiOptions.TimeoutSeconds</c>（默认 120 秒），
    /// 那个数字是给大文件上传用的，不是给"一条语音"用的。
    /// </para>
    /// <para>
    /// 取 8 秒与 <c>SpeechOptions.TimeoutMs</c> 的默认值一致（成功路径是秒级的）；
    /// 这里**不做重试、不做更长的等待** —— 超时就如实标 <c>TranscriptionFailed</c>。
    /// </para>
    /// </remarks>
    private const int SpeechTimeoutMs = 8_000;

    /// <summary>转写来源标注（写进 <see cref="RecordSegment.Transcriber"/>，便于排查"这段字是谁转的"）。</summary>
    private const string SpeechTranscriberLabel = "deepseek-asr";

    /// <summary>
    /// 运行参数。**可热替换**（客户端在「第三方平台接入」页改白名单 / 超时后立即生效）。
    /// </summary>
    private volatile DouyinOptions _options;
    private readonly IChatFilter _filter;
    private readonly ILogger _logger;

    /// <summary>
    /// 语音转写（FR-1.5）。<c>null</c> = 没接线，语音段原样投递（<c>Text</c> 留 <c>null</c>）。
    /// </summary>
    /// <remarks>
    /// 可选依赖：既有单测与调用点没有转写器也能构造（行为与加这个参数之前完全一致）。
    /// </remarks>
    private readonly ISpeechTranscriber? _speech;

    /// <summary>
    /// 入站事件缓冲（单读者 = <c>MessageRouter</c> 那一个循环）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 必须写全 <c>System.Threading.Channels.Channel</c>：本文件命名空间在
    /// <c>ZipperAIQQ.Server.Channels</c> 下，而项目里还有个 <c>ZipperAIQQ.Channel</c> 命名空间，
    /// 裸写 <c>Channel</c> 会被解析到后者（CS0234）。
    /// </remarks>
    private readonly Channel<InboundEvent> _inbox =
        System.Threading.Channels.Channel.CreateUnbounded<InboundEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    /// <summary>最近一次发送的降级说明（会话 → 说明）。**读即清**，见 <see cref="ISendNoticeSink"/>。</summary>
    /// <summary>最近一次投递详情（`通道=api,status=0,图片=1`），供工具层回显。</summary>
    private readonly ConcurrentDictionary<string, string> _lastDelivery = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, string> _lastDegraded = new(StringComparer.Ordinal);

    /// <summary>出站 <c>ack</c> 配对表（requestId → 等待者）。超时 / 失败都会移除，不泄漏。</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DouyinAck>> _pendingAcks =
        new(StringComparer.Ordinal);

    /// <summary>查询 <c>result</c> 配对表（requestId → 等待者）。</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DouyinQueryResult>> _pendingResults =
        new(StringComparer.Ordinal);

    /// <summary>换连接是「停旧 + 起新」，必须串行，否则两次重连会把接收循环叠起来。</summary>
    private readonly SemaphoreSlim _attachGate = new(1, 1);

    private IDouyinConnection? _connection;
    private CancellationTokenSource? _connectionCts;
    private Task? _receiveLoop;

    /// <summary>由 <c>hello</c> 帧写入；读方可能在别的线程，故用 <c>volatile</c> 保证可见性。</summary>
    private volatile string? _selfId;

    // ── 登录管理（2026-10-28）：客户端可直接发起登录 / 退出 / 看二维码 ──
    private volatile string _loginState = DouyinLoginState.Unknown;
    private volatile string? _loginMessage;
    private string? _loginQrBase64;
    private DateTimeOffset? _loginQrAt;

    // ── 浏览器底座（2026-11-20 B1）：驱动身份 / 登录挑战 / 页面体征 ──

    /// <summary>已接受 sidecar 自报的驱动（`im` / `web`）；未握手时为 `null`。</summary>
    private volatile string? _driver;

    /// <summary>最近一次被拒的 sidecar 说明（状态页与日志用）。</summary>
    private volatile string? _driverRejectNote;

    /// <summary>被拒次数（两只 sidecar 抢连时会一直涨，状态页据此提示「另一只还在跑」）。</summary>
    private int _driverRejectCount;

    /// <summary>当前等待回填的登录挑战。</summary>
    private volatile DouyinLoginChallenge? _challenge;

    /// <summary>最近一次浏览器体征。</summary>
    private volatile DouyinBrowserState? _browserState;

    /// <summary>连接对端（日志用；不含凭据）。</summary>
    private volatile string? _transportPeer;

    /// <summary>
    /// 最近一次收到 sidecar 帧的 UTC ticks（<c>0</c> = 还没收到过）。
    /// </summary>
    /// <remarks>
    /// 用 <c>long</c> + <see cref="Interlocked"/> 而不是 <c>DateTimeOffset</c>：
    /// 写方是接收循环、读方是看护线程，结构体赋值不是原子的（会读到半更新的值）。
    /// </remarks>
    private long _lastFrameAtTicks;

    private bool _disposed;

    /// <summary>构造通道（不连接，等 <see cref="AttachAsync"/>）。</summary>
    /// <param name="options">sidecar 配置（超时、分段阈值）。</param>
    /// <param name="filter">
    /// 会话过滤（与 QQ 同一套，按 <c>ChatRef.Platform</c> 取 <c>access.douyin.whitelist/blacklist</c>）。
    /// </param>
    /// <param name="logger">日志。</param>
    /// <param name="speech">
    /// 语音转写器（可选）。抖音侧只有音频 URL，转写由它把 URL 变成文字；
    /// 不注入 / 不可用（没 key、熔断中）时语音段保留 <c>Text = null</c>。
    /// </param>
    /// <remarks>
    /// 2026-10-28：**删掉抖音私有的 <c>allowedSessions</c>**，改用与 QQ 完全一致的
    /// <see cref="IChatFilter"/>（配置入口在「人员与名单」）。同一个概念两处配置必然漂移 ——
    /// 用户实测就问到了"这个不是能在人员与名单里配吗"。
    /// </remarks>
    public DouyinChannel(
        DouyinOptions options,
        IChatFilter filter,
        ILogger logger,
        ISpeechTranscriber? speech = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _filter = filter;
        _logger = logger;
        _speech = speech;
    }

    /// <inheritdoc />
    public string Platform => PlatformName;

    /// <inheritdoc />
    /// <remarks>由 <c>hello</c> 帧驱动：sidecar 没连上（或未登录）时为 <c>null</c>。</remarks>
    public string? SelfId => _selfId;

    /// <inheritdoc />
    /// <remarks>只打日志/持久化用；订阅方不要在这里做重活（它在接收循环里触发）。</remarks>
    public event Action<string>? SelfIdChanged;

    /// <inheritdoc />
    /// <remarks>抖音第一版支持文本 / 图片 / @ / 引用（设计 §1.1）。</remarks>
    public ChannelCapabilities Capabilities =>
        ChannelCapabilities.Text
        | ChannelCapabilities.Image
        | ChannelCapabilities.Mention
        | ChannelCapabilities.Reply;

    /// <summary>当前是否有 sidecar 连接（健康检查 / 断线诊断用）。</summary>
    public bool IsConnected => _connection is not null;

    /// <summary>
    /// 最近一次收到 sidecar 帧的时刻（UTC）；从没收到过为 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// **链路心跳不算**（见 <see cref="HandleFrameAsync"/>）：sidecar 的 <c>ping</c> 只证明
    /// 「那个进程还活着」，浏览器崩了它照样在发 —— 这正是 BUG-11 里"服务端一直显示已连接"的来源。
    /// </remarks>
    public DateTimeOffset? LastFrameAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastFrameAtTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// 已经多久没收到 sidecar 的帧（不含链路心跳）；没收到过 / 没连过为 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 连上的那一刻会把基准刷新成"现在"（新连接本身就是一次活性证据），
    /// 所以刚重连的 sidecar 有一段干净的观察窗口，不会立刻被判成"静默"。
    /// </remarks>
    public TimeSpan? SilentFor
    {
        get
        {
            if (LastFrameAt is not { } last)
            {
                return null;
            }

            var silent = DateTimeOffset.UtcNow - last;
            return silent < TimeSpan.Zero ? TimeSpan.Zero : silent;
        }
    }

    /// <summary>登录状态（见 <see cref="DouyinLoginState"/>）。</summary>
    public string LoginState => _loginState;

    /// <summary>登录相关的补充说明（出错原因 / 提示）。</summary>
    public string? LoginMessage => _loginMessage;

    /// <summary>最近一次二维码（PNG base64；没有则为 null）。</summary>
    public string? LoginQrBase64 => _loginQrBase64;

    /// <summary>最近一次二维码的生成时间。</summary>
    public DateTimeOffset? LoginQrAt => _loginQrAt;

    /// <summary>已接受 sidecar 的驱动（`im` / `web`）；没握手时为 `null`。</summary>
    public string? Driver => _driver;

    /// <summary>最近一次被拒连接的说明（驱动不匹配时非空）。</summary>
    public string? DriverRejectNote => _driverRejectNote;

    /// <summary>连接对端（`ip:port` / `unknown`）。</summary>
    public string? TransportPeer => _transportPeer;

    /// <summary>当前等待用户回填的登录挑战（短信 / 滑块）；没有则 `null`。</summary>
    public DouyinLoginChallenge? Challenge => _challenge;

    /// <summary>最近一次浏览器体征（`browser.state` 帧）。</summary>
    public DouyinBrowserState? BrowserState => _browserState;

    /// <summary>
    /// 让 sidecar 开始登录（客户端点「登录」时调）。
    /// </summary>
    /// <remarks>
    /// 走的是同一条 <c>/ws/channel</c>：sidecar 收到 <c>login.start</c> 后调 douyin-im 登录，
    /// 二维码通过 <c>login.qr</c> 回来 —— 这条链路不需要开新端口。
    /// </remarks>
    public async Task RequestLoginAsync(CancellationToken ct = default)
    {
        var connection = RequireConnection();
        _loginQrBase64 = null;
        _loginQrAt = null;
        _loginState = DouyinLoginState.WaitingQr;
        _loginMessage = null;
        _challenge = null;

        await connection
            .SendAsync(DouyinProtocol.BuildLoginCommand(DouyinFrameTypes.LoginStart), ct)
            .ConfigureAwait(false);

        _logger.Information("已请求 sidecar 发起抖音登录");
    }

    /// <summary>
    /// 退出抖音登录（**只清登录态，sidecar 进程继续跑** —— 用户 2026-10-28 选定的语义）。
    /// </summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        var connection = RequireConnection();

        await connection
            .SendAsync(DouyinProtocol.BuildLoginCommand(DouyinFrameTypes.LoginLogout), ct)
            .ConfigureAwait(false);

        _loginQrBase64 = null;
        _loginQrAt = null;
        _loginState = DouyinLoginState.LoggedOut;
        _loginMessage = null;
        _challenge = null;
        ClearSelfId();

        _logger.Information("已请求 sidecar 退出抖音登录");
    }

    /// <summary>
    /// 回填登录挑战答案（短信码 / 滑块偏移），下发给 sidecar。
    /// </summary>
    /// <remarks>
    /// 三条拒绝路径都要响（不静默丢）：没连上、没有待回填的挑战、类型不匹配 ——
    /// 用户点完「提交」却毫无反应，比报错更难受。
    /// </remarks>
    public async Task SubmitChallengeAsync(string kind, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        var connection = RequireConnection();
        var pending = _challenge;

        if (pending is null)
        {
            throw new InvalidOperationException(
                "当前没有等待回填的登录挑战（可能已自动通过或已超时）；刷新登录状态看看。");
        }

        if (!string.Equals(pending.Kind, kind.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"挑战类型不匹配：当前在等 {pending.Kind}，收到 {kind}。");
        }

        await connection
            .SendAsync(DouyinProtocol.BuildChallengeAnswer(pending.Kind, value.Trim()), ct)
            .ConfigureAwait(false);

        // 已经交出去了：先清掉本地挑战，避免用户连点两次把同一个答案发两遍
        _challenge = null;
        _logger.Information("已回填抖音登录挑战：kind={Kind}", pending.Kind);
    }

    /// <summary>
    /// 热替换运行参数（决策七：客户端在「第三方平台接入」页保存后立即生效）。
    /// </summary>
    /// <remarks>
    /// 只影响"下一次判断"：白名单立即生效；超时 / 文本上限对**已在等 ack** 的那一帧不追溯
    /// （它已经用旧值算出了超时），这是有意的 —— 不为了配置变更去打断进行中的发送。
    /// </remarks>
    public void UpdateOptions(DouyinOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _logger.Information(
            "抖音通道参数已更新：驱动 {Driver} / 白名单 {White} 条 / 黑名单 {Black} 条 / 发送超时 {Send}ms / 文本上限 {Text} 字",
            options.Driver,
            _filter.WhitelistCount(PlatformName),
            _filter.BlacklistCount(PlatformName),
            options.SendTimeoutMs,
            options.MaxTextLength);
    }

    // IsSessionAllowed 已删除（2026-10-28）：改用 IChatFilter，与 QQ 同一套白/黑名单

    /// <summary>
    /// 空实现：抖音是**反向连接**，连接由 sidecar 发起（<see cref="AttachAsync"/>）。
    /// </summary>
    /// <remarks>保留给 <see cref="IMessageChannel"/> 契约（路由层启动时会调一次）。</remarks>
    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <inheritdoc />
    /// <remarks>正常取消时以 <see cref="OperationCanceledException"/> 结束（与接口约定一致）。</remarks>
    public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var inboundEvent in _inbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return inboundEvent;
        }
    }

    /// <summary>
    /// 接入一条新的 sidecar 连接（重连时**替换**旧连接）。
    /// </summary>
    /// <param name="connection">新连接。</param>
    /// <param name="ct">取消令牌。</param>
    /// <remarks>
    /// 先切到新连接再收尾旧连接：这样收尾期间到达的新连接帧不会丢。
    /// 旧连接会被取消 + 关闭，接收循环退出；等它退出有 2s 上限，不会挂住 <c>/ws/channel</c> 的接入。
    /// </remarks>
    public async Task AttachAsync(IDouyinConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _attachGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var previous = _connection;
            var previousCts = _connectionCts;
            var previousLoop = _receiveLoop;

            var cts = new CancellationTokenSource();
            _connection = connection;
            _connectionCts = cts;
            _receiveLoop = Task.Run(() => RunReceiveLoopAsync(connection, cts.Token), CancellationToken.None);

            // 新连接本身就是一次活性证据：把「最后收到帧」的基准挪到现在，
            // 别让上一任连接留下的旧时刻把刚连上的 sidecar 立刻判成"静默"。
            TouchLastFrame();

            if (connection is IDouyinTransport transport)
            {
                _transportPeer = $"{transport.Peer}（{transport.Kind}）";
            }

            if (previous is null)
            {
                _logger.Information("抖音 sidecar 已连接（peer={Peer}）", _transportPeer ?? "unknown");
                return;
            }

            _logger.Information("抖音 sidecar 重连：替换旧连接");

            previousCts?.Cancel();
            await CloseQuietlyAsync(previous, ct).ConfigureAwait(false);
            await WaitForExitAsync(previousLoop).ConfigureAwait(false);
            previousCts?.Dispose();
        }
        finally
        {
            _attachGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SendAsync(OutgoingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 运行时开关（S3-F 补）：关掉后即使老连接还在，也不许再从抖音发出去。
        // 抛异常而不是静默成功 —— 上层会把原因回填给模型（FR-2.3）。
        if (!_options.Enabled)
        {
            throw new InvalidOperationException(
                "抖音接入已停用（客户端「第三方平台接入」里可以打开）。");
        }

        // 路由层把 qq 会话发到抖音通道 = 路由 bug，宁可在通道层炸掉，也不要发到奇怪的地方。
        if (!string.Equals(message.Chat.Platform, PlatformName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"抖音通道只能发送 douyin 会话，收到 {message.Chat.Platform}。",
                nameof(message));
        }

        var connection = RequireConnection();

        var batches = BuildBatches(DowngradeUnsupported(message.Segments), _options.MaxTextLength);
        if (batches.Count == 0)
        {
            throw new ContentInvalidException(
                "douyin",
                "消息没有可发送的内容片段（引用由 replyTo 承载，不单独成帧）。");
        }

        var replyTo = string.IsNullOrEmpty(message.ReplyToMessageId)
            ? message.Segments.OfType<ReplySegment>().Select(segment => segment.MessageId).FirstOrDefault()
            : message.ReplyToMessageId;

        var session = message.Chat.SessionId;

        // 先清掉上一次的降级说明：代发路径（ChatAgent.TrySendAsync）不会来读，
        // 留着会被下一次**完全正常**的发送读走 → 模型被告知"这次降级了"（审查 T-4）。
        _lastDegraded.TryRemove(DegradedKey(session), out _);
        _lastDelivery.TryRemove(DegradedKey(session), out _);

        for (var index = 0; index < batches.Count; index++)
        {
            var requestId = NewRequestId();

            // 引用只跟首帧：分段消息的第二段再带一次引用，对方会看到「回复了两次」。
            var json = DouyinProtocol.BuildOutbound(
                session,
                batches[index],
                index == 0 ? replyTo : null,
                requestId);

            var (degraded, delivery) = await SendAndAwaitAckAsync(connection, requestId, json, index + 1, batches.Count, ct)
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(delivery))
            {
                _lastDelivery[DegradedKey(session)] = delivery;
            }

            if (!string.IsNullOrWhiteSpace(degraded))
            {
                // 多帧时取并集：任一分段降级，整条消息都算降级
                _lastDegraded.AddOrUpdate(
                    DegradedKey(session),
                    degraded,
                    (_, existing) => existing.Contains(degraded, StringComparison.Ordinal)
                        ? existing
                        : $"{existing},{degraded}");
            }
        }

        _logger.Information(
            "抖音消息已发出：会话 {Session}，共 {Count} 帧",
            session,
            batches.Count);
    }

    // ─────────────────────────── ISendNoticeSink ───────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// 抖音的「降级」来自 sidecar 的 <c>ack.degraded</c>（引用 / @ 没还原）。
    /// 会话对不上时返回 <c>null</c>（并发发送不同会话时别把别人的降级说成本次的）。
    /// </remarks>
    public string? TakeLastDegraded(string platform, string sessionId)
    {
        if (!string.Equals(platform, PlatformName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return _lastDegraded.TryRemove(DegradedKey(sessionId), out var degraded) ? degraded : null;
    }

    /// <inheritdoc />
    public string? TakeLastDelivery(string platform, string sessionId)
    {
        if (!string.Equals(platform, PlatformName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return _lastDelivery.TryRemove(DegradedKey(sessionId), out var delivery) ? delivery : null;
    }

    /// <summary>
    /// 会话 ID 的归一化键（<c>douyin:p10086</c> / <c>douyin:g77</c> / <c>10086</c> 都落到 <c>10086</c>）。
    /// </summary>
    /// <remarks>
    /// 写入与读取**必须**用同一个键函数：一个用 <c>ChatRef.SessionId</c>、另一个用手写归一化，
    /// 就会像 2026-11-20 那次一样"存了但永远取不到"（单测当场抓到）。
    /// </remarks>
    private static string DegradedKey(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Empty;
        }

        var chatId = sessionId.StartsWith(PlatformName + ":", StringComparison.Ordinal)
            ? sessionId[(PlatformName.Length + 1)..]
            : sessionId;

        return chatId.Length > 0 && (chatId[0] == 'p' || chatId[0] == 'g') ? chatId[1..] : chatId;
    }

    // ─────────────────────────── IContactDirectory ───────────────────────────

    /// <inheritdoc />
    /// <remarks>走 <c>query.contacts</c> + <c>result</c> 配对；**取不到抛异常**，不返回空列表冒充"没有好友"。</remarks>
    public async Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default)
    {
        var result = await QueryAsync(DouyinFrameTypes.QueryContacts, "好友", ct).ConfigureAwait(false);
        return result.Contacts;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default)
    {
        var result = await QueryAsync(DouyinFrameTypes.QueryGroups, "群", ct).ConfigureAwait(false);
        return result.Groups;
    }

    /// <inheritdoc />
    /// <remarks>抖音 sidecar 只有群列表、没有单个群详情查询（设计 §3.5）。</remarks>
    public Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default) =>
        throw NotSupported("查询单个群详情");

    /// <inheritdoc />
    public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
        string groupId,
        CancellationToken ct = default) =>
        throw NotSupported("查询群成员");

    /// <inheritdoc />
    public Task SetSignatureAsync(string text, CancellationToken ct = default) =>
        throw NotSupported("修改个性签名");

    /// <inheritdoc />
    public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
        throw NotSupported("戳一戳");

    /// <inheritdoc />
    public Task<System.Text.Json.Nodes.JsonNode?> InvokeApiAsync(
        string action,
        System.Text.Json.Nodes.JsonObject? parameters,
        CancellationToken ct = default) =>
        throw NotSupported($"直接调用平台 API（{action}）");

    // ─────────────────────────── 生命周期 ───────────────────────────

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        await _attachGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var connection = _connection;
            var cts = _connectionCts;
            var loop = _receiveLoop;

            _connection = null;
            _connectionCts = null;
            _receiveLoop = null;

            cts?.Cancel();

            if (connection is not null)
            {
                await CloseQuietlyAsync(connection, CancellationToken.None).ConfigureAwait(false);
            }

            await WaitForExitAsync(loop).ConfigureAwait(false);
            cts?.Dispose();
        }
        finally
        {
            _attachGate.Release();
            _attachGate.Dispose();
        }

        // 让 ReceiveAsync 正常结束，而不是永远挂着
        _inbox.Writer.TryComplete();
    }

    // ─────────────────────────── 接收 ───────────────────────────

    /// <summary>一条连接的接收循环：解析帧 → 分发（hello / inbound / ack / result）。</summary>
    private async Task RunReceiveLoopAsync(IDouyinConnection connection, CancellationToken ct)
    {
        try
        {
            await foreach (var json in connection.ReceiveAsync(ct).ConfigureAwait(false))
            {
                // 只认「当前连接」的帧：被替换 / 被拒绝的旧连接在收尾期仍可能把已入队的帧吐出来
                // （`WsDouyinTransport.CloseAsync` 里的 TryComplete 只是"不再写"，不清理队列）。
                if (!ReferenceEquals(Volatile.Read(ref _connection), connection))
                {
                    _logger.Debug("丢弃非当前连接的帧（旧连接收尾期）");
                    continue;
                }

                await HandleFrameAsync(json, connection, ct).ConfigureAwait(false);
            }

            _logger.Information("抖音连接已关闭（sidecar 断开），等待重连");
        }
        catch (OperationCanceledException)
        {
            // 换连接 / 停服：正常路径
        }
        catch (Exception ex)
        {
            // 一条连接坏掉不影响别的平台（验收 7），也不影响本通道等待重连
            _logger.Warning(ex, "抖音连接接收失败，等待 sidecar 重连");
        }
        finally
        {
            // 只有「当前连接」才有资格把自己清掉：重连时旧循环晚退出不能把新连接抹了
            if (ReferenceEquals(Volatile.Read(ref _connection), connection))
            {
                _connection = null;
                // 断线也要把「这一任握过手」的记忆清掉：否则下一次连上来但**不发 hello** 的连接，
                // 会借着上一任的 driver 通过入站闸门（审查 T-3）。
                _driver = null;
                _browserState = null;
            }
        }
    }

    /// <summary>处理一帧；**未知类型 / 畸形帧只记日志，绝不抛出**。</summary>
    private async Task HandleFrameAsync(string json, IDouyinConnection connection, CancellationToken ct)
    {
        if (!DouyinProtocol.TryParseFrame(json, out var frame, out var error) || frame is null)
        {
            // 解不开的帧也证明对端在发东西（网络/编码问题 ≠ 静默），先刷新活性再记日志
            TouchLastFrame();
            _logger.Warning("抖音帧解析失败：{Reason}", error);
            return;
        }

        // ── 活性证据（BUG-11）─────────────────────────────────────────────
        // 只有**入站**帧算：服务端每 25 秒发出去的心跳自证不了什么，
        // 而 sidecar 回过来的 ping/pong 是「那个进程还活着」，浏览器崩了照样在发。
        // browser.state（每 60 秒）与入站消息、login.state 之类才是真证据。
        if (!IsLinkKeepAlive(frame.Type))
        {
            TouchLastFrame();
        }

        switch (frame.Type)
        {
            case DouyinFrameTypes.LoginQr:
            {
                var qr = DouyinProtocol.ParseLoginQr(frame.Data);
                if (qr is null)
                {
                    _logger.Debug("抖音 login.qr 帧体为空，忽略");
                    break;
                }

                _loginQrBase64 = qr.QrCodeBase64;
                _loginQrAt = DateTimeOffset.UtcNow;
                _loginState = DouyinLoginState.WaitingQr;
                _logger.Information("收到抖音登录二维码（长度 {Length}），等待扫码", qr.QrCodeBase64.Length);
                break;
            }

            case DouyinFrameTypes.LoginState:
            {
                var state = DouyinProtocol.ParseLoginState(frame.Data);
                if (state is null)
                {
                    _logger.Debug("抖音 login.state 帧体为空，忽略");
                    break;
                }

                _loginState = state.State;
                _loginMessage = state.Message;

                if (state.State == DouyinLoginState.Online)
                {
                    // 登录成功：二维码与挑战都失效，清掉避免界面还挂着旧码 / 旧弹窗
                    _loginQrBase64 = null;
                    _loginQrAt = null;
                    _challenge = null;
                    UpdateSelfId(state.SelfId);
                    _logger.Information("抖音登录成功：{Nickname}（selfId={SelfId}）", state.Nickname, state.SelfId);
                }
                else if (state.State == DouyinLoginState.LoggedOut)
                {
                    _loginQrBase64 = null;
                    _loginQrAt = null;
                    _challenge = null;
                    ClearSelfId();
                    _logger.Information("抖音已退出登录（sidecar 仍在运行）");
                }
                else if (state.State == DouyinLoginState.Error)
                {
                    _logger.Warning("抖音登录出错：{Message}", state.Message);
                }

                break;
            }

            case DouyinFrameTypes.LoginChallenge:
            {
                var challenge = DouyinProtocol.ParseChallenge(frame.Data);
                if (challenge is null)
                {
                    _logger.Warning("抖音 login.challenge 帧体缺 kind 或类型不认识，已忽略（交回人工）");
                    break;
                }

                _challenge = challenge;
                _logger.Information(
                    "抖音登录需要人工介入：kind={Kind} 提示={Hint}",
                    challenge.Kind,
                    challenge.Hint ?? "-");
                break;
            }

            case DouyinFrameTypes.BrowserState:
            {
                var state = DouyinProtocol.ParseBrowserState(frame.Data);
                if (state is null)
                {
                    _logger.Debug("抖音 browser.state 帧体缺 page，已忽略");
                    break;
                }

                var previous = _browserState;
                _browserState = state;

                // 只在"状态变了"时打 Info，其余时候 Debug（这个帧每 15 分钟就会来一次）
                if (!string.Equals(previous?.Page, state.Page, StringComparison.Ordinal))
                {
                    _logger.Information(
                        "抖音浏览器状态：{Page}（内存 {MemoryMb}MB，上次动作：{Action}）{Note}",
                        state.Page,
                        state.MemoryMb,
                        state.LastAction ?? "-",
                        string.IsNullOrWhiteSpace(state.Note) ? string.Empty : $"；{state.Note}");
                }
                else
                {
                    _logger.Debug("抖音浏览器体征：{Page} / {MemoryMb}MB", state.Page, state.MemoryMb);
                }

                break;
            }

            case DouyinFrameTypes.Hello:
            {
                var hello = DouyinProtocol.ParseHello(frame.Data);
                if (hello is null)
                {
                    _logger.Warning("抖音 hello 帧体为空，忽略");
                    break;
                }

                // 驱动闸门（实施方案 B1）：两个 sidecar 共用同一套帧，靠自报 driver 区分。
                // 不匹配就**拒掉这条连接**（不是只记日志）：否则旧 sidecar 连上来会把新 sidecar 顶掉，
                // 表现成"刚切过去就又开始 10509"。老 sidecar 不带 driver → 按 im 处理。
                var announced = DouyinDriver.Normalize(hello.Driver) ?? DouyinDriver.Im;
                var expected = DouyinDriver.Normalize(_options.Driver) ?? DouyinDriver.Im;

                if (!string.Equals(announced, expected, StringComparison.Ordinal))
                {
                    var count = Interlocked.Increment(ref _driverRejectCount);
                    _driverRejectNote =
                        $"已拒绝 {announced} 底座的 sidecar（自报 driver={announced}，当前 douyin.driver={expected}；累计 {count} 次）";
                    _logger.Warning(
                        "拒绝抖音 sidecar：自报驱动 {Announced}，当前配置 {Expected}（peer={Peer}）；" +
                        "要切换底座请改 douyin.driver",
                        announced,
                        expected,
                        _transportPeer ?? "unknown");

                    await RejectConnectionAsync(connection).ConfigureAwait(false);
                    return;
                }

                _driver = announced;
                _driverRejectNote = null;
                Interlocked.Exchange(ref _driverRejectCount, 0);
                _logger.Information("抖音 sidecar 驱动已确认：{Driver}（peer={Peer}）", announced, _transportPeer ?? "unknown");

                if (hello.Version is { Length: > 0 } version
                    && !string.Equals(version, DouyinProtocol.Version, StringComparison.Ordinal))
                {
                    _logger.Warning(
                        "抖音 sidecar 协议版本为 {Version}，Server 期望 {Expected}，仍按兼容模式继续",
                        version,
                        DouyinProtocol.Version);
                }

                UpdateSelfId(hello.SelfId);
                break;
            }

            case DouyinFrameTypes.Inbound:
            {
                // 没过驱动闸门（还没握手 / 已因驱动不符被拒）的连接，一律不许投递入站：
                // 否则"闸门"只挡住了出站，冒名的 sidecar 抢在 hello 之前发一帧就能进模型（审查 N-6）。
                // 运行时开关（S3-F 补）同理：停用时直接丢，不进库、不进模型。
                if (!IsInboundEventAllowed("入站"))
                {
                    break;
                }

                var message = DouyinProtocol.ParseInbound(frame.Data, PlatformName);
                if (message is null)
                {
                    // stranger（设计 §4.1 明确丢弃）与畸形帧都走这里：Debug 级别，不刷屏
                    _logger.Debug("抖音入站帧未映射（陌生人盒 / 缺字段 / 未知形状），已丢弃");
                    break;
                }

                // 语音补文字（FR-1.5 / BUG-03）：在**投递之前**做完，上层只读 RecordSegment.Text。
                // 转写失败不丢消息、不抛异常（见 TranscribeVoiceAsync 的约定）。
                message = await TranscribeVoiceAsync(message, ct).ConfigureAwait(false);

                // H-5：名单判定上移到路由层；通道一律投递，路由负责留档与"是否处理"。
                await _inbox.Writer.WriteAsync(message, ct).ConfigureAwait(false);
                break;
            }

            case DouyinFrameTypes.CommentNotice:
            {
                // 与 inbound 同一道闸门（BUG-07）：没握手 / 接入停用时一律丢 ——
                // 通知能落地就意味着"别人的话被写进库"，闸门不能只管消息。
                if (!IsInboundEventAllowed("评论通知"))
                {
                    break;
                }

                var notice = DouyinProtocol.ParseCommentNotice(frame.Data);
                if (notice is null)
                {
                    _logger.Debug("抖音 comment.notice 帧体缺 commentId / itemId，已丢弃");
                    break;
                }

                // 关着的时候只留 debug 痕迹：能看出"帧确实到了"，但不占库、不进通知流
                if (!_options.Comment.NoticeEnabled)
                {
                    _logger.Debug(
                        "抖音收到评论通知但未开启记录（douyin.commentNoticeEnabled）：kind={Kind} 评论={CommentId} 作品={ItemId} 正文={Text}",
                        notice.Kind,
                        notice.CommentId,
                        notice.ItemId,
                        Truncate(notice.Text, 60));
                    break;
                }

                // 一律记一条可读日志：谁、在哪条作品、说了什么（正文截断，不落全文）
                _logger.Information(
                    "抖音评论通知：kind={Kind} 作品={ItemId} 评论={CommentId} 来自={Who}（{FromUid}）正文={Text}",
                    notice.Kind,
                    notice.ItemId,
                    notice.CommentId,
                    notice.FromNickname ?? "-",
                    notice.FromUid ?? "-",
                    Truncate(notice.Text, 60));

                // 发布成通知事件（与 QQ 通道同一个入口：写 _inbox，由路由层落库 + 按开关响应）
                await _inbox.Writer.WriteAsync(CreateCommentNotice(notice), ct).ConfigureAwait(false);

                // 是否把 @ 当成一条入站消息投给 Agent：**两道关都要开**（见 DouyinCommentOptions 的注释）
                if (!_options.Comment.NoticeAutoReplyEnabled)
                {
                    break;
                }

                if (!_options.Comment.WriteEnabled)
                {
                    // 说清"为什么没回"：只开投递不开写，用户看到的会是"有记录但不回"，得能在日志里找到原因
                    _logger.Warning(
                        "抖音评论通知不自动回：已开 douyin.commentNoticeAutoReplyEnabled，但 douyin.commentWriteEnabled 关着（写闸门未开）；评论={CommentId} 作品={ItemId}",
                        notice.CommentId,
                        notice.ItemId);
                    break;
                }

                await _inbox.Writer.WriteAsync(CreateCommentMentionMessage(notice), ct).ConfigureAwait(false);
                break;
            }

            case DouyinFrameTypes.Ack:
            {
                var ack = DouyinProtocol.ParseAck(frame.Data);
                if (ack?.RequestId is not { } requestId)
                {
                    _logger.Warning("抖音 ack 帧缺少 requestId，无法配对");
                    break;
                }

                if (_pendingAcks.TryRemove(requestId, out var completion))
                {
                    completion.TrySetResult(ack);
                }
                else
                {
                    // 超时后迟到的 ack：属于正常竞态，Debug 就够
                    _logger.Debug("收到无人等待的抖音 ack（{RequestId}），已忽略", requestId);
                }

                break;
            }

            case DouyinFrameTypes.Result:
            {
                var result = DouyinProtocol.ParseResult(frame.Data);
                if (result?.RequestId is not { } requestId)
                {
                    _logger.Warning("抖音 result 帧缺少 requestId，无法配对");
                    break;
                }

                if (_pendingResults.TryRemove(requestId, out var completion))
                {
                    completion.TrySetResult(result);
                }
                else
                {
                    _logger.Debug("收到无人等待的抖音 result（{RequestId}），已忽略", requestId);
                }

                break;
            }

            case DouyinFrameTypes.Pong:
                break;

            default:
                _logger.Debug("未知抖音帧类型 {Type}，已忽略", frame.Type);
                break;
        }
    }

    /// <summary>
    /// 入站语音补文字（FR-1.5）：把只有 URL 的 <see cref="RecordSegment"/> 换成带转写文本的形式。
    /// </summary>
    /// <remarks>
    /// <para>
    /// **为什么在通道层**：转写是平台能力，上层只读 <see cref="RecordSegment.Text"/>
    /// （FR-1.5 验收口径：模型侧不出现任何语音分支）。
    /// </para>
    /// <para>
    /// **失败不许吞消息**：转写抛异常 / 超时 / 返回 <c>null</c> 时，消息照旧投递，
    /// 只是把 <see cref="RecordSegment.Text"/> 留 <c>null</c> 并置
    /// <see cref="RecordSegment.TranscriptionFailed"/> = <c>true</c> ——
    /// 「没试」与「试了没拿到」对模型的下一步是两件事（后者该追问一句）。
    /// </para>
    /// <para>
    /// 没有转写器 / 转写器不可用（没 key、熔断中）时**原样返回**，与加这个能力之前的行为一致。
    /// </para>
    /// </remarks>
    private async Task<IncomingMessage> TranscribeVoiceAsync(IncomingMessage message, CancellationToken ct)
    {
        if (_speech is not { IsAvailable: true } speech)
        {
            return message;
        }

        // 只有「有地址但没文本」的语音段需要动；一条消息里通常只有一段
        if (!message.Segments.Any(static segment => segment is RecordSegment { Text: null, Url: { Length: > 0 } }))
        {
            return message;
        }

        var segments = message.Segments.ToArray();
        for (var index = 0; index < segments.Length; index++)
        {
            if (segments[index] is RecordSegment { Text: null, Url: { Length: > 0 } url } record)
            {
                segments[index] = await TranscribeOneAsync(speech, record, url, ct).ConfigureAwait(false);
            }
        }

        return message with { Segments = segments };
    }

    /// <summary>
    /// 转写一段语音；**任何失败都只标注、不抛**（取消由上层 ct 触发的除外）。
    /// </summary>
    private async Task<MessageSegment> TranscribeOneAsync(
        ISpeechTranscriber speech,
        RecordSegment record,
        string url,
        CancellationToken ct)
    {
        // 只给 URL：MessageId / FilePath 是 NapCat 那套取音频的抓手
        // （fetch_ptt_text 要 message_id、record.data.path 要本地文件），
        // 抖音这条链路上两者都不存在 —— 传一个假值会让转写器去查一个不存在的东西。
        var clip = new AudioClip(FileId: null, Url: url);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SpeechTimeoutMs);

        try
        {
            var text = await speech.TranscribeAsync(clip, deadline.Token).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(text))
            {
                return record with { Text = text.Trim(), Transcriber = SpeechTranscriberLabel };
            }

            if (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                _logger.Warning("抖音语音转写超时（{Ms}ms），已按失败标注", SpeechTimeoutMs);
            }
            else
            {
                // 转写器自己已经把原因写进日志（取音频失败 / 接口失败 / 空文本），这里不重复刷屏
                _logger.Debug("抖音语音转写没拿到文本，已按失败标注");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 停服 / 换连接：不是转写的错，交给上层收尾
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.Warning("抖音语音转写被取消（超时 {Ms}ms），已按失败标注", SpeechTimeoutMs);
        }
        catch (Exception ex)
        {
            // 转写器按契约应该自己吞异常；这里兜一层是为了"一个坏的实现不许拖垮接收循环"
            _logger.Warning(ex, "抖音语音转写异常，已按失败标注（消息照旧投递）");
        }

        // 如实标注：试过了，但没拿到（区别于"没试"）
        return record with { TranscriptionFailed = true };
    }

    /// <summary>hello 驱动 SelfId：值变了才触发事件（避免每次重连都刷一遍持久化）。</summary>
    private void UpdateSelfId(string? selfId)
    {
        if (string.IsNullOrWhiteSpace(selfId)
            || string.Equals(_selfId, selfId, StringComparison.Ordinal))
        {
            return;
        }

        _selfId = selfId;
        _logger.Information("抖音自身账号已确认：{SelfId}", selfId);
        SelfIdChanged?.Invoke(selfId);
    }

    /// <summary>
    /// 清掉 selfId（退出登录时用）。
    /// </summary>
    /// <remarks>
    /// 不能复用 <see cref="UpdateSelfId"/>：它对 <c>null</c> 是"忽略"（防止被空帧冲掉），
    /// 结果退出登录后 selfId 一直留着，界面看起来像"还登录着"（2026-10-28 实测）。
    /// </remarks>
    private void ClearSelfId()
    {
        if (string.IsNullOrEmpty(_selfId))
        {
            return;
        }

        _selfId = null;
        _logger.Information("抖音 selfId 已清空（退出登录）");
    }

    // ─────────────────────────── 发送 / 查询 ───────────────────────────

    /// <summary>发一帧并等 ack；超时/失败抛异常（不吞）。</summary>
    /// <returns>降级说明（<c>reply_to</c> 等）；没有降级返回 <c>null</c>。</returns>
    private async Task<(string? Degraded, string? Delivery)> SendAndAwaitAckAsync(
        IDouyinConnection connection,
        string requestId,
        string json,
        int sequence,
        int total,
        CancellationToken ct)
    {
        var completion = new TaskCompletionSource<DouyinAck>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = string.Empty;

        // 先登记再发：ack 可能比 SendAsync 的返回还快
        _pendingAcks[requestId] = completion;
        try
        {
            try
            {
                await connection.SendAsync(json, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException
                                          or ObjectDisposedException
                                          or System.Net.Sockets.SocketException
                                          or IOException)
            {
                throw new ChannelUnavailableException("douyin", $"抖音连接不可用：{ex.Message}", ex);
            }

            var timeout = TimeSpan.FromMilliseconds(Math.Max(1, _options.SendTimeoutMs));
            DouyinAck ack;
            try
            {
                ack = await completion.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new ChannelSendFailedException(
                    "douyin",
                    $"抖音发送超时：{_options.SendTimeoutMs}ms 内没收到 ack（第 {sequence}/{total} 帧）。");
            }

            if (!ack.Ok)
            {
                throw new ChannelSendFailedException(
                    "douyin",
                    $"抖音发送失败：{ack.Error ?? "sidecar 未给出原因"}"
                    + (string.IsNullOrWhiteSpace(ack.Code) ? string.Empty : $"（失败码 {ack.Code}）"));
            }

            // 把「这条是怎么发出去的」一并带回去（调用方按会话记账）
            delivery = string.Join(
                ",",
                new[]
                {
                    string.IsNullOrWhiteSpace(ack.Via) ? null : $"通道={ack.Via}",
                    ack.Status is null ? null : $"status={ack.Status}",
                    ack.Images is > 0 ? $"图片={ack.Images}" : null,
                }.Where(part => part is not null));

            if (!string.IsNullOrWhiteSpace(ack.Degraded))
            {
                // 发是发出去了，但**不是原样**：日志留痕 + 通知出口留给工具层（模型要知道少了什么）
                _logger.Warning("抖音发送降级：{Degraded}（第 {Sequence}/{Total} 帧）", ack.Degraded, sequence, total);
                return (ack.Degraded, delivery.Length == 0 ? null : delivery);
            }

            return (null, delivery.Length == 0 ? null : delivery);
        }
        finally
        {
            // 超时 / 成功 / 异常都清掉：pending 表不允许长垃圾
            _pendingAcks.TryRemove(requestId, out _);
        }
    }

    /// <summary>查询候选（<c>query.*</c> + <c>result</c> 配对）。</summary>
    private Task<DouyinQueryResult> QueryAsync(string type, string label, CancellationToken ct) =>
        QueryAsync(type, label, payload: null, _options.QueryTimeoutMs, ct);

    /// <summary>
    /// 带参数、可指定超时的查询（媒体请求用：下载 + 解码比查询慢得多，不能共用 <c>queryTimeoutMs</c>）。
    /// </summary>
    /// <param name="type">帧类型。</param>
    /// <param name="label">日志里怎么叫它（「好友」/「视频详情」）。</param>
    /// <param name="payload">业务参数；<c>null</c> = 只带 requestId。</param>
    /// <param name="timeoutMs">等 <c>result</c> 的上限（毫秒）。</param>
    /// <param name="ct">取消令牌。</param>
    private async Task<DouyinQueryResult> QueryAsync(
        string type,
        string label,
        System.Text.Json.Nodes.JsonObject? payload,
        int timeoutMs,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var connection = RequireConnection();
        var requestId = NewRequestId();
        var completion = new TaskCompletionSource<DouyinQueryResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingResults[requestId] = completion;
        try
        {
            var json = payload is null
                ? DouyinProtocol.BuildQuery(type, requestId)
                : DouyinProtocol.BuildMediaRequest(type, requestId, payload);

            await connection.SendAsync(json, ct).ConfigureAwait(false);

            var effectiveTimeout = Math.Max(1, timeoutMs);
            var timeout = TimeSpan.FromMilliseconds(effectiveTimeout);
            DouyinQueryResult result;
            try
            {
                result = await completion.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"抖音{label}查询超时：{effectiveTimeout}ms 内没收到 result。");
            }

            if (!result.Ok)
            {
                throw new InvalidOperationException(
                    $"抖音{label}查询失败：{result.Error ?? "sidecar 未给出原因"}");
            }

            return result;
        }
        finally
        {
            _pendingResults.TryRemove(requestId, out _);
        }
    }

    // ─────────────────────────── IDouyinMediaSource（B4 视频媒体） ───────────────────────────

    /// <inheritdoc />
    bool Media.IDouyinMediaSource.IsReady => !_disposed && _connection is not null && _options.Enabled;

    /// <inheritdoc />
    string Media.IDouyinMediaSource.NotReadyReason
    {
        get
        {
            if (_disposed)
            {
                return "抖音通道已释放。";
            }

            if (!_options.Enabled)
            {
                return "抖音接入已停用（客户端「第三方平台接入」里可以打开）。";
            }

            return _connection is null
                ? "抖音未连接：浏览器底座还没连上 /ws/channel（视频工具暂时不可用）。"
                : string.Empty;
        }
    }

    /// <inheritdoc />
    async Task<Media.DouyinVideoInfo> Media.IDouyinMediaSource.ResolveVideoAsync(
        string itemId, int timeoutMs, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        // 与抽帧/抽音同口径：sidecar 的 timeout 管它自己的动作，服务端多等宽限的那一段，
        // 否则服务端先超时、sidecar 随后回来的 result 落进「无人等待」被丢（白打一次平台接口）
        var payload = new System.Text.Json.Nodes.JsonObject { ["itemId"] = itemId };
        var result = await QueryAsync(
                DouyinFrameTypes.MediaVideo, "视频详情", payload, timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        return DouyinProtocol.ParseMediaVideo(result.Data)
               ?? throw new InvalidOperationException(
                   "抖音视频详情响应解析失败（sidecar 没回 video 或缺 id）。");
    }

    /// <inheritdoc />
    async Task<Media.DouyinVideoFrames> Media.IDouyinMediaSource.CaptureFramesAsync(
        string itemId,
        IReadOnlyList<long> timesMs,
        int maxWidth,
        int maxVideoBytes,
        int timeoutMs,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentNullException.ThrowIfNull(timesMs);

        if (timesMs.Count == 0)
        {
            throw new ArgumentException("抽帧时间点是空的。", nameof(timesMs));
        }

        var times = new System.Text.Json.Nodes.JsonArray();
        foreach (var t in timesMs)
        {
            times.Add(t);
        }

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["itemId"] = itemId,
            ["timesMs"] = times,
            ["maxWidth"] = maxWidth,
            ["maxVideoBytes"] = maxVideoBytes,
            ["timeoutMs"] = timeoutMs,
        };

        var result = await QueryAsync(
                DouyinFrameTypes.MediaFrames, "视频抽帧", payload, timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        var frames = DouyinProtocol.ParseMediaFrames(result.Data)
                     ?? throw new InvalidOperationException(
                         "抖音抽帧响应解析失败（sidecar 回了图但解不出 base64）。");

        _logger.Debug(
            "抖音抽帧完成：id={ItemId} 张数={Count} 尺寸={Width}x{Height} 时长={DurationMs}ms",
            itemId, frames.Frames.Count, frames.Width, frames.Height, frames.DurationMs);

        return frames;
    }

    /// <inheritdoc />
    async Task<Media.DouyinAudioSlice> Media.IDouyinMediaSource.ExtractAudioAsync(
        string itemId,
        long startMs,
        long endMs,
        int maxVideoBytes,
        int timeoutMs,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        if (endMs <= startMs)
        {
            throw new ArgumentException($"音频区间不合法：{startMs}–{endMs} 毫秒。", nameof(endMs));
        }

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["itemId"] = itemId,
            ["startMs"] = startMs,
            ["endMs"] = endMs,
            ["maxVideoBytes"] = maxVideoBytes,
            ["timeoutMs"] = timeoutMs,
        };

        var result = await QueryAsync(
                DouyinFrameTypes.MediaAudio, "视频音频", payload, timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        return DouyinProtocol.ParseMediaAudio(result.Data)
               ?? throw new InvalidOperationException(
                   "抖音音频响应解析失败（sidecar 没回 wav 或时间区间不合法）。");
    }

    // ─────────────────────────── IDouyinCommentSource（B5 评论区） ───────────────────────────

    /// <inheritdoc />
    bool Douyin.IDouyinCommentSource.IsReady =>
        !_disposed && _connection is not null && _options.Enabled;

    /// <inheritdoc />
    string Douyin.IDouyinCommentSource.NotReadyReason
    {
        get
        {
            if (_disposed)
            {
                return "抖音通道已释放。";
            }

            if (!_options.Enabled)
            {
                return "抖音接入已停用（客户端「第三方平台接入」里可以打开）。";
            }

            return _connection is null
                ? "抖音未连接：浏览器底座还没连上 /ws/channel（评论工具暂时不可用）。"
                : string.Empty;
        }
    }

    /// <inheritdoc />
    async Task<Douyin.DouyinCommentList> Douyin.IDouyinCommentSource.ListAsync(
        string itemId, int maxPages, int maxComments, int timeoutMs, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["itemId"] = itemId,
            ["maxPages"] = Math.Max(1, maxPages),
            ["maxComments"] = Math.Max(1, maxComments),
            ["timeoutMs"] = Math.Max(1_000, timeoutMs),
        };

        // 与媒体请求同口径：sidecar 的 timeout 管它自己的动作，服务端多等一段宽限，
        // 否则服务端先超时、sidecar 随后回来的 result 落进「无人等待」被丢掉（白翻一遍评论区）
        var result = await QueryAsync(
                DouyinFrameTypes.CommentList, "评论列表", payload, timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        var list = DouyinProtocol.ParseCommentList(result.Data)
                   ?? throw new InvalidOperationException(
                       "抖音评论响应解析失败（sidecar 没回 itemId）。");

        _logger.Debug(
            "抖音读评论完成：id={ItemId} 条数={Count} 页数={Pages} 截断={Truncated}",
            itemId, list.Comments.Count, list.Pages, list.Truncated);

        return list;
    }

    /// <inheritdoc />
    async Task<Douyin.DouyinCommentReplyResult> Douyin.IDouyinCommentSource.ReplyAsync(
        Douyin.DouyinCommentReplyRequest request, int timeoutMs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ItemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Text);

        var result = await QueryAsync(
                DouyinFrameTypes.CommentReply, "回评论", request.ToPayload(), timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        var reply = DouyinProtocol.ParseCommentReply(result.Data)
                    ?? throw new InvalidOperationException(
                        "抖音回评论的响应解析失败（sidecar 没回 itemId）。");

        _logger.Information(
            "抖音回评论完成：id={ItemId} 干跑={DryRun} 定位={MatchedBy} 回读={Readback}",
            request.ItemId, reply.DryRun, reply.MatchedBy ?? "-", reply.Readback);

        return reply;
    }

    // ─────────────────────────── 内部工具 ───────────────────────────

    // ─────────────────────────── 评论通知（BUG-07） ───────────────────────────

    /// <summary>
    /// 入站类帧的共用闸门（握手未确认 / 接入停用 ⇒ 丢弃）。
    /// </summary>
    /// <param name="label">日志里怎么叫这类帧（「入站」/「评论通知」）。</param>
    /// <remarks>
    /// 抽出来是因为 BUG-07 又加了一条入站路径：闸门抄两遍，迟早只改一边 ——
    /// 而漏掉的这一边意味着"冒名的 sidecar 抢在 hello 之前发一帧就能进模型"（审查 N-6）。
    /// </remarks>
    private bool IsInboundEventAllowed(string label)
    {
        if (_driver is null)
        {
            _logger.Debug("丢弃未完成握手的连接发来的{Label}帧（driver 未确认）", label);
            return false;
        }

        if (!_options.Enabled)
        {
            _logger.Debug("抖音接入已停用，丢弃{Label}帧", label);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 评论通知 → 平台无关的通知事件（发到既有通知通道）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 会话用「评论者 ↔ 我的私聊」，因为 <see cref="ChatRef"/> 没有"评论区"这种类型：
    /// 通知的落库 / 开关 / 前端展示都按会话走，挂在私聊上至少能说清"是谁"。
    /// </para>
    /// <para>
    /// <see cref="IncomingNotice.Extra"/> 里带 <c>itemId</c> / <c>commentId</c>：
    /// 这两个 id 是唯一能回到那条评论的抓手，丢掉它们通知就只是个"有人提到了你"的哑提示。
    /// </para>
    /// </remarks>
    private IncomingNotice CreateCommentNotice(DouyinCommentNotice notice)
    {
        var actor = new SenderInfo
        {
            UserId = notice.FromUid ?? UnknownUser,
            Nickname = notice.FromNickname,
            // 评论区来的人不一定是好友：**不猜**（埋点用 IsFriend 的地方会看到 false）
            IsFriend = false,
        };

        return new IncomingNotice
        {
            Chat = new ChatRef
            {
                Platform = PlatformName,
                Type = ChatType.Private,
                Id = notice.FromUid ?? UnknownUser,
            },
            // 平台没给通知时间（帧里只有 content 与 id）：如实取当前时间，别假装是平台时间戳
            OccurredAt = DateTimeOffset.UtcNow,
            EventId = $"comment-notice:{notice.CommentId}",
            Type = NoticeType.DouyinCommentMention,
            RawType = DouyinFrameTypes.CommentNotice,
            Actor = actor,
            RelatedMessageId = notice.CommentId,
            Extra = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = notice.Kind,
                ["itemId"] = notice.ItemId,
                ["commentId"] = notice.CommentId,
                ["text"] = notice.Text,
                ["noticeId"] = notice.NoticeId ?? string.Empty,
            },
        };
    }

    /// <summary>
    /// 评论通知 → 一条「入站消息」（投给 Agent，让它用 <c>douyin_comment_reply</c> 去回）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么走消息而不是自己发：模型需要 <c>itemId</c> 才能调工具，而工具的参数只能从上下文拿。
    /// 把 id 写进正文是唯一不需要动 <see cref="IncomingMessage"/> 契约的办法
    /// （与 sidecar 的 <c>[视频 id=…]</c> 同一思路）。
    /// </para>
    /// <para>
    /// <see cref="InboundEvent.EventId"/> 用评论 id 派生：同一条评论重复到达时靠 Messages 的唯一索引兜住，
    /// 不会让模型对同一条评论回两次。
    /// </para>
    /// </remarks>
    private IncomingMessage CreateCommentMentionMessage(DouyinCommentNotice notice)
    {
        var action = notice.Kind switch
        {
            "at" => "在评论里 @ 了你",
            "comment" => "评论了你",
            _ => "在评论区提到了你",
        };

        var text =
            $"[抖音评论] 有人{action}（作品 id={notice.ItemId}，评论 id={notice.CommentId}，"
            + $"来自 {notice.FromNickname ?? "某人"}（{notice.FromUid ?? UnknownUser}））：{notice.Text}";

        return new IncomingMessage
        {
            Chat = new ChatRef
            {
                Platform = PlatformName,
                Type = ChatType.Private,
                Id = notice.FromUid ?? UnknownUser,
            },
            OccurredAt = DateTimeOffset.UtcNow,
            EventId = $"comment-notice:{notice.CommentId}",
            Sender = new SenderInfo
            {
                UserId = notice.FromUid ?? UnknownUser,
                Nickname = notice.FromNickname,
                IsFriend = false,
            },
            Segments = [new TextSegment(text)],
        };
    }

    /// <summary>日志用截断（正文不进日志全文：那是别人写的话）。</summary>
    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max] + "…";
    }

    // ─────────────────────────── 段落降级 ───────────────────────────

    /// <summary>
    /// 把「本平台没有的富文本段」降级成纯文本段（G8：<see cref="MarkdownSegment"/>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 抖音的字幕只有纯文本 + 表情：<see cref="MarkdownSegment"/> 若不在这里降级，
    /// <see cref="DouyinProtocol.BuildOutbound"/> 的兜底分支只会拼出 <c>[不支持的消息]</c> ——
    /// 用户一个字的正文都收不到。
    /// </para>
    /// <para>
    /// 为什么降级成 <see cref="TextSegment"/> 而不是在协议层特判：文本段能顺带吃到
    /// <see cref="BuildBatches"/> 的**长度分帧**（markdown 正文常常比一条消息的上限长）。
    /// </para>
    /// </remarks>
    private static IReadOnlyList<MessageSegment> DowngradeUnsupported(
        IReadOnlyList<MessageSegment> segments)
    {
        if (!segments.Any(segment => segment is MarkdownSegment))
        {
            return segments;   // 绝大多数消息走这条：不额外分配
        }

        return segments
            .Select(segment => segment switch
            {
                MarkdownSegment markdown => (MessageSegment)new TextSegment(markdown.Text),
                _ => segment,
            })
            .ToArray();
    }

    /// <summary>
    /// 把一条消息切成若干批（每批 = 一帧 <c>outbound</c>）。
    /// </summary>
    /// <remarks>
    /// 平台单条文本上限 <see cref="DouyinOptions.MaxTextLength"/>：超了不是"截断"，而是**分帧发**，
    /// 否则用户只会看到前一半。非文本段按原顺序留在各自批次里。
    /// </remarks>
    private static List<IReadOnlyList<MessageSegment>> BuildBatches(
        IReadOnlyList<MessageSegment> segments,
        int maxTextLength)
    {
        var limit = maxTextLength > 0 ? maxTextLength : int.MaxValue;
        var batches = new List<IReadOnlyList<MessageSegment>>();
        var current = new List<MessageSegment>();
        var currentLength = 0;

        void Flush()
        {
            if (current.Count == 0)
            {
                return;
            }

            batches.Add(current.ToArray());
            current.Clear();
            currentLength = 0;
        }

        foreach (var segment in segments)
        {
            if (segment is ReplySegment)
            {
                // 引用走帧级 replyTo，不进 segments
                continue;
            }

            if (segment is TextSegment text)
            {
                foreach (var chunk in DouyinProtocol.SplitText(text.Text, limit))
                {
                    if (currentLength > 0 && currentLength + chunk.Length > limit)
                    {
                        Flush();
                    }

                    current.Add(new TextSegment(chunk));
                    currentLength += chunk.Length;
                }

                continue;
            }

            current.Add(segment);
        }

        Flush();
        return batches;
    }

    /// <summary>当前是否已连上 sidecar（供恢复循环判断）。</summary>
    bool IRecoverableChannel.IsConnected => IsConnected;

    /// <summary>
    /// 抖音的「恢复」是**空操作**：服务端没有出站连接，连接由 sidecar 反向连入。
    /// 这里只把当前状态如实报回去，让共用的恢复循环继续按退避等待。
    /// </summary>
    Task<bool> IRecoverableChannel.TryRecoverAsync(CancellationToken ct) => Task.FromResult(IsConnected);

    private IDouyinConnection RequireConnection()
    {
        // 运行时开关先判：关掉时即使连接还在，也按"未启用"回答 —— 否则会误报"未连接"，
        // 排查时让人以为 sidecar 挂了。
        if (!_options.Enabled)
        {
            throw new InvalidOperationException(
                "抖音接入已停用（客户端「第三方平台接入」里可以打开）。");
        }

        return _connection
            ?? throw new ChannelUnavailableException(
                "douyin",
                "抖音未连接：sidecar 尚未连入 /ws/channel（或已断开），无法发送。");
    }

    /// <summary>
    /// 拒掉一条连接：关掉它，并把当前连接指针清掉（如果指向它）。
    /// </summary>
    /// <remarks>
    /// 不清指针的话，`SendAsync` 会继续往这条"已被拒绝"的连接上发，
    /// 用户看到的是"发送超时"而不是"底座配错了"，排查方向直接跑偏。
    /// </remarks>
    private async Task RejectConnectionAsync(IDouyinConnection connection)
    {
        if (ReferenceEquals(Volatile.Read(ref _connection), connection))
        {
            _connection = null;
            // 状态位跟着清：否则状态页会一直显示上一任的 driver / 页面体征，
            // 与实际（此刻没连上）不一致 —— 这种"看起来还活着"的假象最耽误排查。
            _driver = null;
            _browserState = null;
        }

        await CloseQuietlyAsync(connection, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task CloseQuietlyAsync(IDouyinConnection connection, CancellationToken ct)
    {
        try
        {
            await connection.CloseAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "关闭抖音连接时出错（忽略）");
        }
    }

    /// <summary>等接收循环退出，有上限；超时只记日志，不能挂住调用方。</summary>
    private async Task WaitForExitAsync(Task? loop)
    {
        if (loop is null)
        {
            return;
        }

        try
        {
            await loop.WaitAsync(ReceiveLoopExitTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.Debug("抖音旧接收循环未在 {Seconds}s 内退出（忽略）", ReceiveLoopExitTimeout.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            // 被取消 = 正常退出路径
        }
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("N");

    /// <summary>刷新「最后收到帧」的时刻（UTC）。</summary>
    private void TouchLastFrame() =>
        Interlocked.Exchange(ref _lastFrameAtTicks, DateTimeOffset.UtcNow.Ticks);

    /// <summary>
    /// 这个帧类型是不是**只证明链路**（sidecar 进程活着），不能证明浏览器 / 页面活着。
    /// </summary>
    private static bool IsLinkKeepAlive(string frameType) =>
        string.Equals(frameType, DouyinFrameTypes.Ping, StringComparison.Ordinal)
        || string.Equals(frameType, DouyinFrameTypes.Pong, StringComparison.Ordinal);

    private static NotSupportedException NotSupported(string action) =>
        new($"抖音通道不支持{action}：第一版只做文本 / 图片 / @ / 引用（设计 §1.2）。");
}
