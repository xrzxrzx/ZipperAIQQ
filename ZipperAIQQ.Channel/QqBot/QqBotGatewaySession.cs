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
/// 连接循环重新调 <see cref="ConnectAsync"/>。平台轮换（<c>op=7</c>）立即重连，异常断开才退避，
/// "退避策略"只有一份（<c>ReconnectPolicy</c>）。
/// </para>
/// <para>
/// 曾经试过 <c>op=6</c> Resume（v0.7.0）：真机 22 次 <c>op=7</c> 零回包，还多花 2 秒探活，
/// 并偶发 <c>op=9</c> 二次重连。该路径已整条移除，重连一律直接 <c>op=2</c> Identify。
/// </para>
/// <para>
/// ⚠️ <b>一条连接上只允许一个未完成的 <c>ReceiveAsync</c></b>。
/// 这里用的是 <see cref="IClientTransport"/> 的**推送式接收循环**（连上后由它自己循环读、逐帧回调），
/// 所以不存在"我又发了一个 Receive"这种自伤写法：两条读同时挂在一个 socket 上，入站帧会被静默吞掉。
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
    private const int OpReconnect = 7;
    private const int OpInvalidSession = 9;
    private const int OpHello = 10;
    private const int OpHeartbeatAck = 11;

    /// <summary>Hello 里没有 <c>heartbeat_interval</c> 时的兜底（实测值）。</summary>
    private const int FallbackHeartbeatMs = 41_250;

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

    private volatile bool _wasReconnectRequested;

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

    /// <summary>
    /// 最近一次连接是不是被**平台主动要求重连**（<c>op=7</c>）结束的。
    /// </summary>
    /// <remarks>上层据此立即重连（不走退避），并把平台轮换记成 Information；异常断开仍退避并记 Warning。</remarks>
    public bool WasReconnectRequested => _wasReconnectRequested;

    /// <summary>建立连接并完成握手；失败抛异常（由上层退避重试）。</summary>
    /// <param name="uri">网关地址。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task ConnectAsync(Uri uri, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uri);

        _hello = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _heartbeatIntervalMs = 0;
        _missedAcks = 0;
        _wasReconnectRequested = false;
        _hasSeq = false;

        _transport.EventHandler = OnFrameAsync;
        await _transport.ConnectAsync(uri, null, ct).ConfigureAwait(false);

        await WaitHelloAsync(ct).ConfigureAwait(false);
        await IdentifyAsync(ct).ConfigureAwait(false);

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

    /// <summary>协议要求的鉴权串（<c>QQBot {token}</c>）—— Identify 使用。</summary>
    private async Task<string> GetAuthorizationAsync(CancellationToken ct)
    {
        var token = await _auth.GetTokenAsync(ct).ConfigureAwait(false);
        return $"QQBot {token}";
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
                _logger.Information("平台要求重连（op=7，正常轮换），立即重连（不走退避）");
                _ = AbortAsync();
                break;

            case OpInvalidSession:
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
            if (string.Equals(type, QqBotEventMapper.ReadyType, StringComparison.Ordinal))
            {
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
    /// 主动断开：复位传输层（abort socket），上层循环看到 <c>Completion</c> 结束就会重连
    /// （平台轮换立即重连，真失败退避）。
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
}
