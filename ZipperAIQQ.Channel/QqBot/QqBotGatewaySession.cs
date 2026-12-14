using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// 官方网关的一次会话（Hello → Identify → 心跳 → dispatch）。
/// </summary>
/// <remarks>
/// <para>
/// <b>只做一连接内的事</b>：连不上、掉线、被要求重连，都由上层（<see cref="QqBotChannel"/>）的
/// 退避循环重新调 <see cref="ConnectAsync"/>。这样"退避策略"只有一份（<c>ReconnectPolicy</c>）。
/// </para>
/// <para>
/// ⚠️ <b>会话是跨连接的</b>：平台每隔 32~119 分钟主动发 <c>op=7</c> 要求重连（实测 2026-12-13 生产日志
/// 19 次，与业务流量无关，是平台侧的会话轮换）。旧实现每次都当"新会话"重新 Identify（<c>op=2</c>），
/// 于是轮换那 2 秒里平台推的事件**不补发**、客户端 <c>connected</c> 也跟着翻一次 false/true。
/// 现在记住 READY 的 <c>session_id</c> 与最后一条 <c>s</c>，重连时优先 <c>op=6</c> Resume —— 补齐断档、
/// 连接语义上不断，只有 Resume 被拒（会话过期）才退回 Identify。
/// </para>
/// <para>
/// ⚠️ <b>但这个网关并不响应 <c>op=6</c></b>（真机证据 2026-12-14，v0.7.0 上线后 13 小时，见
/// <see cref="ResumeTimeoutSeconds"/> 的注释）：Resume 发出去既不回 <c>RESUMED</c> 也不回 <c>op=9</c>。
/// 所以现在的走法是「2 秒探一下 → 没动静就<b>不再抛异常</b>，同一条连接上补发 Identify」，并把这个事实记进
/// <see cref="ResumeUnsupported"/>，让上层后续重连直接 Identify，连那 2 秒都不花。
/// </para>
/// <para>
/// ⚠️ <b>一条连接上只允许一个未完成的 <c>ReceiveAsync</c></b>。
/// 这里用的是 <see cref="IClientTransport"/> 的**推送式接收循环**（连上后由它自己循环读、逐帧回调），
/// 所以不存在"我又发了一个 Receive"这种自伤写法 —— 第一版探针就是栽在"带超时的轮询"上：
/// 超时后补发一个 ReceiveAsync，两条读同时挂在一个 socket 上，入站帧被静默吞掉。
/// </para>
/// <para>
/// 心跳间隔**从 Hello 帧里读**（实测 41250 ms），不写死 45 s；收到的 <c>op=11</c> 是免费的存活探针：
/// 连续两次没有 ACK 说明接收路径已经坏了，主动断开重连。
/// </para>
/// </remarks>
internal sealed class QqBotGatewaySession
{
    private const int OpDispatch = 0;
    private const int OpHeartbeat = 1;
    private const int OpIdentify = 2;
    private const int OpResume = 6;
    private const int OpReconnect = 7;
    private const int OpInvalidSession = 9;
    private const int OpHello = 10;
    private const int OpHeartbeatAck = 11;

    /// <summary>Hello 里没有 <c>heartbeat_interval</c> 时的兜底（实测值）。</summary>
    private const int FallbackHeartbeatMs = 41_250;

    /// <summary>
    /// 等 Resume 结果的上限（秒）：既没有 <c>RESUMED</c> 也没有 <c>op=9</c> 就判定"这个网关不说话"。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是 2 秒（而不是原来的 10 秒）：</b>真机证据（v0.7.0 上线后 13 小时，2026-12-14 生产日志）——
    /// 平台发 <c>op=7</c> <b>22 次</b>、<c>Resume 成功</c> <b>0 次</b>，每一次都是同一个异常：
    /// <c>ChannelUnavailableException: Resume 在 10 s 内没有任何结果（既没有 RESUMED 也没有 op=9）。</c>
    /// 也就是说这个网关**根本不响应 <c>op=6</c>**，"等久一点就能等到"从未发生过。
    /// </para>
    /// <para>
    /// <b>那 10 秒的代价是实打实的：</b>11:48:51 收到 op=7 → 干等 10 s 超时 → 抛异常 → 退避 →
    /// 11:49:08 才重新握手，用户实感空窗 <b>17 秒</b>，比不做 Resume（直接 Identify）更糟。
    /// 2 秒足以区分"在回包"与"不说话"（Hello 与 dispatch 都是毫秒级返回的）。
    /// </para>
    /// <para>
    /// 上限还要再被 <see cref="QqBotOptions.ConnectTimeoutSeconds"/> 夹一次（见 <c>WaitResumeResultAsync</c>）。
    /// </para>
    /// </remarks>
    private const int ResumeTimeoutSeconds = 2;

    private readonly IClientTransport _transport;
    private readonly IQqBotTokenSource _auth;
    private readonly QqBotOptions _options;
    private readonly ILogger _logger;
    private readonly string _platform;

    private TaskCompletionSource<bool>? _hello;
    private CancellationTokenSource? _heartbeatCts;
    private Task? _heartbeatTask;
    private int _heartbeatIntervalMs;
    private int _missedAcks;
    private long _lastSeq;
    private bool _hasSeq;

    /// <summary>
    /// READY 帧里的会话凭据（<c>d.session_id</c>）—— **跨连接保留**，它是 Resume 的唯一凭据。
    /// </summary>
    /// <remarks>
    /// 为什么不在 <see cref="ConnectAsync"/> 里清空：一条连接结束不等于会话结束（平台 op=7 只换连接）。
    /// 清空的时机只有"平台判定会话无效（op=9）"与"Resume 被拒"，两者都会立刻重新 Identify 换新的。
    /// </remarks>
    private volatile string? _sessionId;

    /// <summary>正在等结果的 Resume（<c>true</c> = 已恢复，<c>false</c> = 被拒）。</summary>
    private volatile TaskCompletionSource<bool>? _resume;

    /// <summary>
    /// 上一条连接被收摊的时刻：Resume 成功后用它算"断了多久"。
    /// </summary>
    /// <remarks>
    /// ⚠️ 不能用"最近一帧的时间"：新连接的 Hello 会先到，那样算出来的永远是 0 秒。
    /// 日志要报的是**用户实际感知的断档**（含退避等待），所以锚点只能是旧连接结束的时刻。
    /// </remarks>
    private DateTimeOffset _disconnectedAt;

    private volatile bool _wasReconnectRequested;

    /// <summary>
    /// 是否已经证明"这个网关不响应 <c>op=6</c> Resume"（第一次判定后进程内一直为 <c>true</c>）。
    /// </summary>
    /// <remarks>
    /// 依据同 <see cref="ResumeTimeoutSeconds"/>：真机 22 次 op=7 里 Resume 一次都没回过包。
    /// 只由"限时内无响应"这一条路置位；<c>op=9</c>（会话过期）**不置位** —— 那说明网关是活的，
    /// 下次 Resume 仍可能成功，两者语义不同。
    /// </remarks>
    private volatile bool _resumeUnsupported;

    /// <summary>READY：机器人全局账号（<c>user.id</c>）。</summary>
    public event Action<string>? Ready;

    /// <summary>业务事件：类型串 + <c>d</c>。</summary>
    public event Action<string, JsonObject>? Dispatch;

    public QqBotGatewaySession(
        IClientTransport transport,
        IQqBotTokenSource auth,
        QqBotOptions options,
        ILogger logger,
        string platform)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _transport = transport;
        _auth = auth;
        _options = options;
        _logger = logger;
        _platform = platform;
    }

    /// <summary>当前连接是否已建立（WS 层）。</summary>
    public bool IsConnected => _transport.IsConnected;

    /// <summary>平台会话 id（READY 的 <c>session_id</c>）；没有则 <c>null</c>（从没连成功过）。</summary>
    /// <remarks>上层用它判断"这一次重连值不值得先试 Resume"。</remarks>
    public string? SessionId => _sessionId;

    /// <summary>
    /// 这个网关是否已被证明**不响应 Resume**（首次判定后进程内一直为 <c>true</c>）。
    /// </summary>
    /// <remarks>
    /// 上层（<see cref="QqBotChannel"/>）据此直接走 Identify：既然从没回过包，那 2 秒也不该白花。
    /// 不置位的情形只有一个 —— 传输层在等待期间自己断了（那说明不了网关认不认 Resume）。
    /// </remarks>
    public bool ResumeUnsupported => _resumeUnsupported;

    /// <summary>
    /// 最近一次连接是不是被**平台主动要求重连**（<c>op=7</c>）结束的。
    /// </summary>
    /// <remarks>上层据此选日志级别：平台轮换是正常事（Information），异常断开才该是 Warning。</remarks>
    public bool WasReconnectRequested => _wasReconnectRequested;

    /// <summary>建立连接并完成握手；失败抛异常（由上层退避重试）。</summary>
    /// <param name="uri">网关地址。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="preferResume">
    /// 有可恢复的会话（<see cref="SessionId"/> + 最后一条 <c>s</c>）时是否优先发 <c>op=6</c> Resume。
    /// 上层只在"上一次连接真的成功过"时传 <c>true</c>。
    /// </param>
    public async Task ConnectAsync(Uri uri, CancellationToken ct, bool preferResume = false)
    {
        ArgumentNullException.ThrowIfNull(uri);

        _hello = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _heartbeatIntervalMs = 0;
        _missedAcks = 0;
        _wasReconnectRequested = false;

        _transport.EventHandler = OnFrameAsync;
        await _transport.ConnectAsync(uri, null, ct).ConfigureAwait(false);

        await WaitHelloAsync(ct).ConfigureAwait(false);

        // ⚠️ 顺序有意义：`_hasSeq` / `_lastSeq` 是**上一个连接**留下的恢复位置，
        //    必须先读出来再决定走哪条路；走 Identify（新会话）才重置它们。
        var sessionId = _sessionId;
        if (preferResume && !string.IsNullOrWhiteSpace(sessionId) && _hasSeq)
        {
            if (!await ResumeAsync(sessionId!, _lastSeq, ct).ConfigureAwait(false))
            {
                // 握手还没结束连接就断了：心跳与"已握手"都没意义，交给上层（Completion 已结束）退避重连。
                // 凭据与 seq 原样保留 —— 断的是 socket，不是会话，下次重连仍值得先试 Resume。
                return;
            }
        }
        else
        {
            _hasSeq = false;
            await IdentifyAsync(ct).ConfigureAwait(false);
        }

        StartHeartbeat();

        _logger.Information(
            "QQ 官方网关已握手：{Uri}（心跳 {Interval} ms，intents {Intents}）",
            uri, _heartbeatIntervalMs, _options.Intents);
    }

    /// <summary>停掉心跳（连接本身由上层复位）。</summary>
    /// <remarks>
    /// 心跳的 <see cref="CancellationTokenSource"/> 在这里**连取消带释放**收干净：
    /// 只 cancel 不 dispose 的话，每次重连都会漏掉一个 CTS（挂在定时器上的注册表也跟着漏）。
    /// 传输层不在这里释放 —— 所有权在 <see cref="QqBotChannel"/>（见其 <c>DisposeAsync</c>）。
    /// </remarks>
    public async Task StopAsync()
    {
        // 断档计时的锚点：Resume 成功后要报"用户实际断了几秒"（含退避等待）
        _disconnectedAt = DateTimeOffset.UtcNow;

        var heartbeatCts = Interlocked.Exchange(ref _heartbeatCts, null);

        try
        {
            heartbeatCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经停过了
        }

        var heartbeat = _heartbeatTask;
        _heartbeatTask = null;

        if (heartbeat is not null)
        {
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
        }

        // 心跳任务已经 await 完，此时释放 CTS 不会让 token 的使用方踩到 ObjectDisposedException
        heartbeatCts?.Dispose();

        _transport.EventHandler = null;
    }

    /// <summary>
    /// 等 Hello（<c>op=10</c>），超时抛 <see cref="ChannelUnavailableException"/>。
    /// </summary>
    /// <remarks>
    /// 竞速必须能被**双向取消**：以前直接 <c>Task.Delay(timeout, ct)</c> 与 Hello 竞速且不取消输的一方，
    /// 于是每次重连都残留一个最长 <see cref="QqBotOptions.ConnectTimeoutSeconds"/> 秒的定时器。
    /// 这里用一个 CTS 同时管"超时"和"输掉的一方"，谁赢了都在 <c>finally</c> 里把它 cancel 掉
    /// （被取消的 Delay 任务是 Canceled 状态，不产生未观测异常）。
    /// </remarks>
    private async Task WaitHelloAsync(CancellationToken ct)
    {
        var hello = _hello ?? throw new InvalidOperationException("网关握手状态丢失（Hello 等待器为空）。");

        ct.ThrowIfCancellationRequested();

        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        race.CancelAfter(TimeSpan.FromSeconds(_options.ConnectTimeoutSeconds));

        Task first;
        try
        {
            // Timeout.InfiniteTimeSpan + 自己的 token：超时与"输掉的一方"共用同一个开关
            var pending = Task.Delay(Timeout.InfiniteTimeSpan, race.Token);
            first = await Task.WhenAny(hello.Task, pending).ConfigureAwait(false);
        }
        finally
        {
            // Hello 赢了 → 收掉定时器；超时/取消赢了 → 这里的 cancel 是幂等的
            race.Cancel();
        }

        if (first == hello.Task)
        {
            await hello.Task.ConfigureAwait(false);
            return;
        }

        ct.ThrowIfCancellationRequested();
        throw new ChannelUnavailableException(
            _platform, $"网关在 {_options.ConnectTimeoutSeconds} s 内没有返回 Hello（op=10）。");
    }

    private async Task IdentifyAsync(CancellationToken ct)
    {
        var token = await GetAuthorizationAsync(ct).ConfigureAwait(false);

        var payload = new JsonObject
        {
            ["op"] = OpIdentify,
            ["d"] = new JsonObject
            {
                ["token"] = token,

                // ⚠️ intents 必须精确：全订阅会被回 op=9 + close 4014 disallowed intents（实测）
                ["intents"] = _options.Intents,

                ["shard"] = new JsonArray(0, 1),

                // `$` 开头的键名是协议要求，不能改名、不能省略
                ["properties"] = new JsonObject
                {
                    ["$os"] = "windows",
                    ["$browser"] = "zipperaiqq",
                    ["$device"] = "zipperaiqq",
                },
            },
        };

        await _transport.SendAsync(payload).ConfigureAwait(false);
        _logger.Debug("已发送 Identify（intents={Intents}）", _options.Intents);
    }

    /// <summary>
    /// 发 <c>op=6</c> Resume 并等结果；**接不上就在同一条连接上补发 Identify**。
    /// </summary>
    /// <param name="sessionId">上一个会话的 id。</param>
    /// <param name="seq">上一个会话收到的最后一条 <c>s</c>（平台据此补发断档事件）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>
    /// <c>false</c> = 等待期间**传输层已经断了**（连都没了，谈不上恢复，后续心跳与握手指令都不该发）；
    /// <c>true</c> = 连接还活着（要么恢复成功，要么已经改走 Identify）。
    /// </returns>
    /// <remarks>
    /// 四条走法，别混：
    /// <list type="number">
    ///   <item>回 <c>RESUMED</c> → 恢复成功（<c>_missedAcks</c> 归零、心跳由调用方起、seq 接上）；</item>
    ///   <item>回 <c>op=9</c>（或 <c>RESUMED</c> 里明确 <c>resume=false</c>）→ 会话已过期 → 同一条连接补发 Identify；</item>
    ///   <item>限时内什么都没有 → **这个网关不响应 Resume**（真机 22/22 全是这条）→ 记
    ///        <see cref="ResumeUnsupported"/>、清掉过期凭据、同一条连接补发 Identify。
    ///        <b>不抛异常</b>：异常只会让上层白退避一次、把 17 秒空窗重演一遍，而这时的连接本身是好的
    ///        （Hello 都收到了），没理由为"没收到回复"把一条活的连接扔掉；</item>
    ///   <item>等待期间传输层结束 → 立刻收手，返回 <c>false</c>（不发 Identify、不动凭据、
    ///        不置 <see cref="ResumeUnsupported"/> —— 断线说明不了网关认不认 Resume）。</item>
    /// </list>
    /// </remarks>
    private async Task<bool> ResumeAsync(string sessionId, long seq, CancellationToken ct)
    {
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _resume = pending;

        try
        {
            var token = await GetAuthorizationAsync(ct).ConfigureAwait(false);

            var payload = new JsonObject
            {
                ["op"] = OpResume,
                ["d"] = new JsonObject
                {
                    ["token"] = token,
                    ["session_id"] = sessionId,
                    ["seq"] = seq,
                },
            };

            await _transport.SendAsync(payload).ConfigureAwait(false);
            _logger.Debug("已发送 Resume（session={SessionId}，seq={Seq}）", sessionId, seq);

            var outcome = await WaitResumeResultAsync(pending.Task, ct).ConfigureAwait(false);

            if (outcome == ResumeOutcome.Resumed)
            {
                // 恢复成功：心跳带的是上一个连接最后那条 s，平台从 seq+1 开始补发
                _lastSeq = seq;
                _hasSeq = true;
                Interlocked.Exchange(ref _missedAcks, 0);

                _logger.Information(
                    "QQ 官方网关已恢复会话（Resume），间隔 {Seconds} 秒",
                    DisconnectGapSeconds());
                return true;
            }

            if (outcome == ResumeOutcome.TransportClosed)
            {
                // 连接自己断了：发不出去，也不该把"断线"记成"网关不认 Resume"。
                // 凭据与 seq 全部保留（会话可能还活着），上层 Completion 已结束 → 退避后重连再试。
                _logger.Information("Resume 等待期间网关连接已关闭，交由上层退避重连");
                return false;
            }

            // 剩下两条都属于"这条会话接不上了"：凭据与 seq 都是旧会话的 —— 凭据清掉（别再拿它撞），
            // seq 由新 READY 重新给（Identify 起的新会话要从头算）。
            _sessionId = null;
            _hasSeq = false;

            if (outcome == ResumeOutcome.Rejected)
            {
                _logger.Information("Resume 被拒（会话已过期），已改走 Identify");
            }
            else
            {
                // 无响应 ≠ 过期：网关活着，只是不响应 op=6。记住它，后续重连连这 2 秒都不花。
                _resumeUnsupported = true;
                _logger.Information("Resume 无响应（该网关不支持续会话），改走 Identify");
            }

            await IdentifyAsync(ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _resume = null;
        }
    }

    /// <summary>
    /// 等 Resume 结果 —— **四者竞速**：帧到达（<c>RESUMED</c> 与 <c>op=9</c> 都经 <see cref="_resume"/> 落地）、
    /// 传输层结束、超时、外层取消。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 传输层必须一起观察：socket 一断，"等结果"这件事就不存在了。原来只跟超时竞速，
    /// 断线时还得把整个窗口干等完才反应 —— 白拖时间。
    /// </para>
    /// <para>
    /// 优先级就是参数顺序：<paramref name="pending"/> 排第一位，所以"刚开始等之前就已经回来的
    /// <c>RESUMED</c>"不会被误判成断线。
    /// </para>
    /// </remarks>
    private async Task<ResumeOutcome> WaitResumeResultAsync(Task<bool> pending, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 上限不能超过上层给的握手预算（ConnectOnceAsync 的 15 s 超时会把整段包住），
        // 否则"Resume 超时"永远先被外层取消掉，看起来就像握手整体超时。
        var budget = Math.Max(1, Math.Min(ResumeTimeoutSeconds, _options.ConnectTimeoutSeconds));

        // 快照一次：真实实现的 Completion 是"每条连接一个"（ResetAsync 才重建），
        // 只有拿同一个实例，WhenAny 之后的 `first == transportClosed` 比较才有意义。
        var transportClosed = _transport.Completion;

        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        race.CancelAfter(TimeSpan.FromSeconds(budget));

        Task first;
        try
        {
            var timeout = Task.Delay(Timeout.InfiniteTimeSpan, race.Token);
            first = await Task.WhenAny(pending, transportClosed, timeout).ConfigureAwait(false);
        }
        finally
        {
            // 与 WaitHelloAsync 同一口径：谁赢了都在这里收掉定时器
            race.Cancel();
        }

        if (first == pending)
        {
            return await pending.ConfigureAwait(false) ? ResumeOutcome.Resumed : ResumeOutcome.Rejected;
        }

        if (first == transportClosed)
        {
            return ResumeOutcome.TransportClosed;
        }

        ct.ThrowIfCancellationRequested();
        return ResumeOutcome.NoResponse;
    }

    /// <summary>协议要求的鉴权串（<c>QQBot {token}</c>）—— Identify 与 Resume **共用这一份**。</summary>
    private async Task<string> GetAuthorizationAsync(CancellationToken ct)
    {
        var token = await _auth.GetTokenAsync(ct).ConfigureAwait(false);
        return $"QQBot {token}";
    }

    /// <summary>上一条连接结束到现在过去了多少秒（Resume 日志用；还没断过就是 0）。</summary>
    private int DisconnectGapSeconds()
    {
        if (_disconnectedAt == default)
        {
            return 0;
        }

        var gap = (DateTimeOffset.UtcNow - _disconnectedAt).TotalSeconds;
        return gap <= 0 ? 0 : (int)Math.Round(gap);
    }

    private void StartHeartbeat()
    {
        _heartbeatCts?.Dispose();
        _heartbeatCts = new CancellationTokenSource();
        var token = _heartbeatCts.Token;

        // 间隔必须从 Hello 帧里读（实测 41250 ms）
        var interval = TimeSpan.FromMilliseconds(
            _heartbeatIntervalMs > 0 ? _heartbeatIntervalMs : FallbackHeartbeatMs);

        _heartbeatTask = Task.Run(
            async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(interval, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    if (!_transport.IsConnected)
                    {
                        return;
                    }

                    if (_missedAcks >= 2)
                    {
                        _logger.Warning(
                            "QQ 官方网关连续 {Count} 次心跳没有 ACK，判定接收路径已坏，主动重连", _missedAcks);
                        await AbortAsync().ConfigureAwait(false);
                        return;
                    }

                    Interlocked.Increment(ref _missedAcks);

                    try
                    {
                        await _transport.SendAsync(BuildHeartbeat()).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(ex, "QQ 官方网关心跳发送失败");
                        return;
                    }
                }
            },
            token);
    }

    private JsonObject BuildHeartbeat()
    {
        // 心跳带**最新**的 s；一次 dispatch 都没有时 d 为 null
        JsonValue? seq = _hasSeq ? JsonValue.Create(_lastSeq) : null;
        return new JsonObject { ["op"] = OpHeartbeat, ["d"] = seq };
    }

    private ValueTask OnFrameAsync(JsonNode json)
    {
        var op = QqBotJson.ReadInt(json, "op");

        switch (op)
        {
            case OpHello:
                _heartbeatIntervalMs = QqBotJson.ReadInt(json["d"] as JsonObject, "heartbeat_interval")
                    ?? FallbackHeartbeatMs;
                _hello?.TrySetResult(true);
                break;

            case OpHeartbeatAck:
                Interlocked.Exchange(ref _missedAcks, 0);
                break;

            case OpDispatch:
                HandleDispatch(json);
                break;

            case OpReconnect:
                // 平台侧的会话轮换（实测 32~119 分钟一次、与业务流量无关）：不是故障，
                // 以前这条打 Warning，用户日志里看到的"老是断开"就是它。
                _wasReconnectRequested = true;
                _logger.Information("平台要求重连（op=7，正常轮换），准备恢复会话");
                _ = AbortAsync();
                break;

            case OpInvalidSession:
                if (_resume is { } resume)
                {
                    // Resume 正在等结果：op=9 = 会话已失效。交给 ResumeAsync 在**同一条连接**上补发 Identify，
                    // 这里不能再走 ReIdentifyAsync（两条路同时补发 Identify 会被平台判重复）。
                    resume.TrySetResult(false);
                    break;
                }

                _logger.Warning("网关判定会话无效（op=9），重新 Identify");
                _ = ReIdentifyAsync();
                break;

            default:
                _logger.Debug("忽略未知 op={Op} 的网关帧", op);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void HandleDispatch(JsonNode? frame)
    {
        if (frame is not JsonObject json)
        {
            return;
        }

        if (QqBotJson.ReadLong(json, "s") is { } seq)
        {
            _lastSeq = seq;
            _hasSeq = true;
        }

        var type = QqBotJson.ReadOptional(json, "t");
        if (string.IsNullOrWhiteSpace(type) || json["d"] is not JsonObject data)
        {
            return;
        }

        try
        {
            // RESUMED 不是业务事件：只对正在等结果的 Resume 有意义，绝不往上游漏（漏下去会变成一条
            // NoticeType.Unknown 通知，把"连接恢复"当成人际事件推给编排层）。
            if (string.Equals(type, QqBotEventMapper.ResumedType, StringComparison.Ordinal))
            {
                HandleResumed(data);
                return;
            }

            if (string.Equals(type, QqBotEventMapper.ReadyType, StringComparison.Ordinal))
            {
                // 会话凭据：跨连接保留，重连时 Resume 用它换回同一个会话（断档事件会被补发）
                var sessionId = QqBotJson.ReadOptional(data, "session_id");
                if (!string.IsNullOrWhiteSpace(sessionId))
                {
                    _sessionId = sessionId;
                }

                var selfId = QqBotJson.ReadOptional(data["user"] as JsonObject, "id");
                if (!string.IsNullOrWhiteSpace(selfId))
                {
                    Ready?.Invoke(selfId);
                }

                return;
            }

            Dispatch?.Invoke(type, data);
        }
        catch (Exception ex)
        {
            // 一条事件处理失败不该把整条连接搞崩
            _logger.Error(ex, "处理 {Type} 事件时出错", type);
        }
    }

    /// <summary>
    /// <c>RESUMED</c>：只有<b>明确</b>写 <c>resume=false</c> 才算被拒（平台正常成功时 <c>d</c> 就是空对象，
    /// 把它当失败会让每次 op=7 都退回 Identify —— 正是本次要修的病）。
    /// </summary>
    private void HandleResumed(JsonObject data)
    {
        var resume = _resume;
        if (resume is null)
        {
            // 恢复完成后平台可能再补一帧（或不请自来）：不需要处理，但留痕便于对日志
            _logger.Debug("收到非等待期的 RESUMED 帧（忽略）");
            return;
        }

        if (data["resume"] is JsonValue flag
            && flag.TryGetValue<bool>(out var accepted)
            && !accepted)
        {
            resume.TrySetResult(false);
            return;
        }

        resume.TrySetResult(true);
    }

    private async Task ReIdentifyAsync()
    {
        try
        {
            await IdentifyAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "重新 Identify 失败，转为重连");
            await AbortAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 主动断开：复位传输层（abort socket），上层循环看到 <c>Completion</c> 结束就会退避重连。
    /// </summary>
    /// <remarks>
    /// 不用 <c>CloseAsync</c>：我们正在接收循环的回调里，等关闭握手会让读循环停在自己身上。
    /// </remarks>
    private async Task AbortAsync()
    {
        try
        {
            if (_transport is IResettableTransport resettable)
            {
                await resettable.ResetAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "复位网关连接时出错（继续重连）");
        }
    }

    /// <summary>一次 Resume 等待的四种结局（见 <c>ResumeAsync</c> 的 remarks）。</summary>
    private enum ResumeOutcome
    {
        /// <summary>回 <c>RESUMED</c>：会话已恢复。</summary>
        Resumed,

        /// <summary>回 <c>op=9</c>（或 <c>RESUMED</c> 带 <c>resume=false</c>）：会话已过期。</summary>
        Rejected,

        /// <summary>限时内什么都没回：这个网关不响应 <c>op=6</c>。</summary>
        NoResponse,

        /// <summary>等待期间传输层自己结束了（socket 断了）。</summary>
        TransportClosed,
    }
}
