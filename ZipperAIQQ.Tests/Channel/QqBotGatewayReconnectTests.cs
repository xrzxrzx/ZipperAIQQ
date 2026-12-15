using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 网关重连：平台 <c>op=7</c> 是正常轮换，重连一律直接 <c>op=2</c> Identify，不发 <c>op=6</c> Resume。
/// </summary>
/// <remarks>
/// 通过公开面（<see cref="QqBotChannel.StartAsync"/> + 假传输层）断言实际帧序列与重连时序。
/// 历史事实：v0.7.0 曾试过 <c>op=6</c> Resume，真机 22 次 <c>op=7</c> 零回包、还多花 2 秒探活，
/// 并偶发 <c>op=9</c> 二次重连；该路径已整条移除。
/// </remarks>
public sealed class QqBotGatewayReconnectTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    /// <summary>op=7：平台要求重连（实测帧形状，<c>s</c>/<c>t</c>/<c>d</c> 全 null）。</summary>
    private const string ReconnectFrame = """{"op":7,"s":null,"t":null,"d":null}""";

    private static QqBotOptions Options => new()
    {
        AppId = "app",
        AppSecret = "secret",
        WebSocketUrl = "wss://example.invalid/websocket",
    };

    [Fact]
    public async Task 首次连接首帧是Identify且从不发Resume()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await channel.StartAsync();
        await WaitUntilAsync(() => transport.FrameCount(0) >= 1);

        var first = transport.Frame(0, 0)!;
        Assert.Equal(2, Op(first));

        var d = Assert.IsType<JsonObject>(first["d"]);
        Assert.Equal("QQBot FAKE_TOKEN", (string?)d["token"]);
        Assert.NotNull(d["intents"]);
        Assert.Null(d["session_id"]);
        Assert.Null(d["seq"]);

        Assert.DoesNotContain(transport.Frames(0), frame => Op(frame) == 6);
    }

    [Fact]
    public async Task 收到op7后会话主动结束且上层重连仍直接Identify()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await channel.StartAsync();
        await WaitUntilAsync(() => transport.FrameCount(0) >= 1);
        Assert.Equal(2, Op(transport.Frame(0, 0)!));

        // READY + 一条业务帧把 seq 推到 2；即使有过会话与 seq，重连也不得再发 Resume。
        await transport.PushAsync(QqBotFixtures.Ready);
        await WaitUntilAsync(() => channel.SelfId is not null);
        await transport.PushAsync(QqBotFixtures.C2c);

        var resetsBefore = transport.ResetCount;
        await transport.PushAsync(ReconnectFrame);

        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(5));

        Assert.True(transport.ResetCount > resetsBefore, "op=7 后应由会话主动复位并结束旧连接");
        Assert.Equal(2, transport.ConnectionCount);

        var firstAfterReconnect = transport.Frame(1, 0)!;
        Assert.Equal(2, Op(firstAfterReconnect));
        Assert.DoesNotContain(transport.Frames(1), frame => Op(frame) == 6);

        var d = Assert.IsType<JsonObject>(firstAfterReconnect["d"]);
        Assert.Null(d["session_id"]);
        Assert.Null(d["seq"]);

        // 看护循环靠这个（粘性）标志判断「这次断开是平台轮换、不是故障」，从而不发恢复告警。
        Assert.True(channel.LastDisconnectWasPlatformRequested);
    }

    [Fact]
    public async Task 平台轮换后立即重连不走退避()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await channel.StartAsync();
        await WaitUntilAsync(() => transport.FrameCount(0) >= 1);

        var watch = Stopwatch.StartNew();
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(5));
        watch.Stop();

        // 旧路径的首次失败退避是 DelayFor(1) = 2 s；立即重连应远低于这个值。
        Assert.True(
            watch.Elapsed < TimeSpan.FromMilliseconds(1500),
            $"平台轮换后等待了 {watch.ElapsedMilliseconds} ms，仍经过退避");
        Assert.Equal(2, transport.ConnectionCount);
        Assert.Equal(2, Op(transport.Frame(1, 0)!));
        Assert.True(channel.LastDisconnectWasPlatformRequested);
    }

    [Fact]
    public async Task 意外断开仍走退避后重连()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await channel.StartAsync();
        await WaitUntilAsync(() => transport.FrameCount(0) >= 1);

        var watch = Stopwatch.StartNew();
        await transport.ResetAsync(); // 没有 op=7 的外部断开
        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(5));
        watch.Stop();

        // 成功连接后 attempt 归零；意外断开走 attempt++（1）→ DelayFor(1) = 2 s。
        Assert.True(
            watch.Elapsed >= TimeSpan.FromMilliseconds(1800),
            $"意外断开只等待了 {watch.ElapsedMilliseconds} ms，没有走退避");
        Assert.Equal(2, transport.ConnectionCount);
        Assert.Equal(2, Op(transport.Frame(1, 0)!));
        Assert.False(channel.LastDisconnectWasPlatformRequested);
    }

    // ─────────────────────────── 辅助 ───────────────────────────

    private static int Op(JsonObject frame) => (int)frame["op"]!;

    /// <summary>按条件轮询（与 <c>QqBotChannelTests</c> 同一口径，不打长 sleep）。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail("等不到预期状态（超时）");
    }

    private static QqBotChannel CreateChannel(RecordingTransport transport)
    {
        var api = new StubApi();

        // 真的走完握手需要真 token；这里不发网络，端点直接给一个假的
        return new QqBotChannel(
            Options,
            transport,
            new QqBotAuth(new FixedEndpoint()),
            api,
            new QqBotMediaUploader(api, TimeProvider.System, Logger),
            Logger,
            TimeProvider.System);
    }

    /// <summary>给出真 token 的端点（仍然不发网络）。</summary>
    private sealed class FixedEndpoint : IQqBotTokenEndpoint
    {
        public Task<QqBotToken> FetchAsync(CancellationToken ct) =>
            Task.FromResult(new QqBotToken("FAKE_TOKEN", TimeSpan.FromSeconds(7200)));
    }

    /// <summary>
    /// 会记录**每条连接实际发出的帧**的传输层，并且能按指令"平台要求重连 / 掉线"。
    /// </summary>
    /// <remarks>
    /// 记录帧而不是记录内部状态：重连行为可观测的事实就是"发了什么、顺序如何、何时重连"。
    /// <see cref="IResettableTransport"/> 必须实现 —— 通道在 op=7 后靠 <c>ResetAsync</c> 结束旧连接。
    /// </remarks>
    private sealed class RecordingTransport : IClientTransport, IResettableTransport
    {
        private readonly object _gate = new();
        private readonly List<List<JsonObject>> _connections = [];
        private TaskCompletionSource? _completion;
        private volatile bool _connected;
        private int _resetCount;

        public Func<JsonNode, ValueTask>? EventHandler { get; set; }

        public bool IsConnected => _connected;

        public Task Completion
        {
            get
            {
                lock (_gate)
                {
                    return _completion?.Task ?? Task.CompletedTask;
                }
            }
        }

        public int ConnectionCount
        {
            get
            {
                lock (_gate)
                {
                    return _connections.Count;
                }
            }
        }

        public int ResetCount
        {
            get
            {
                lock (_gate)
                {
                    return _resetCount;
                }
            }
        }

        public event Action<WebSocketTransportState>? StateChanged
        {
            add { }
            remove { }
        }

        public async Task ConnectAsync(Uri uri, string? accessToken = null, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _connections.Add([]);
                _connected = true;
            }

            // Hello 必须由传输层在连上时推（与真实实现一致），Identify 由会话自己发
            await PushAsync(QqBotFixtures.Hello);
        }

        public Task SendAsync(JsonNode message)
        {
            if (message is not JsonObject frame)
            {
                return Task.CompletedTask;
            }

            lock (_gate)
            {
                if (_connections.Count > 0)
                {
                    // 深拷贝：会话侧之后可能改这个对象（心跳每轮重建，但别赌）
                    _connections[^1].Add((JsonObject)frame.DeepClone());
                }
            }

            return Task.CompletedTask;
        }

        public Task CloseAsync(WebSocketCloseStatus status) => Task.CompletedTask;

        public void Attach(WebSocket socket)
        {
        }

        public Task ResetAsync(CancellationToken ct = default)
        {
            TaskCompletionSource? ending;

            lock (_gate)
            {
                _resetCount++;
                ending = _completion;
                _completion = null;
                _connected = false;
            }

            ending?.TrySetResult();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                _completion?.TrySetResult();
                _completion = null;
                _connected = false;
            }

            return ValueTask.CompletedTask;
        }

        /// <summary>把一帧推给通道（走它真实的帧处理路径）。</summary>
        public ValueTask PushAsync(string json)
        {
            if (EventHandler is not { } handler)
            {
                return ValueTask.CompletedTask;
            }

            return handler(JsonNode.Parse(json)!);
        }

        /// <summary>第 <paramref name="index"/> 条连接发出的帧数。</summary>
        public int FrameCount(int index)
        {
            lock (_gate)
            {
                return index < _connections.Count ? _connections[index].Count : 0;
            }
        }

        /// <summary>第 <paramref name="index"/> 条连接发出的第 <paramref name="frame"/> 帧。</summary>
        public JsonObject? Frame(int index, int frame)
        {
            lock (_gate)
            {
                return index < _connections.Count && frame < _connections[index].Count
                    ? _connections[index][frame]
                    : null;
            }
        }

        /// <summary>第 <paramref name="index"/> 条连接的帧快照。</summary>
        public IReadOnlyList<JsonObject> Frames(int index)
        {
            lock (_gate)
            {
                return index < _connections.Count ? [.. _connections[index]] : [];
            }
        }
    }

    /// <summary>假 API：这些用例不发出站消息，只提供网关地址之外的默认值。</summary>
    private sealed class StubApi : IQqBotApiClient
    {
        public Task<QqBotGatewayInfo> GetGatewayAsync(CancellationToken ct) =>
            Task.FromResult(new QqBotGatewayInfo { Url = "wss://example.invalid/websocket" });

        public Task<QqBotSendResponse> SendMessageAsync(
            bool isGroup, string openId, JsonObject body, CancellationToken ct) =>
            Task.FromResult(new QqBotSendResponse { Id = "MSG_ID", RefIdx = "REFIDX_SELF" });

        public Task<QqBotMediaUploadResult> UploadFileAsync(
            bool isGroup, string openId, int fileType, string url, CancellationToken ct) =>
            Task.FromResult(new QqBotMediaUploadResult
            {
                FileInfo = "FILE_INFO",
                FileUuid = "uuid",
                TtlSeconds = 86_400,
            });

        public Task<QqBotGroupInfoDto?> GetGroupInfoAsync(string groupOpenId, CancellationToken ct) =>
            Task.FromResult<QqBotGroupInfoDto?>(null);

        public Task<QqBotBotStateDto?> GetBotStateAsync(string groupOpenId, CancellationToken ct) =>
            Task.FromResult<QqBotBotStateDto?>(null);

        public Task<QqBotUserInfoDto?> GetUserInfoAsync(string userOpenId, CancellationToken ct) =>
            Task.FromResult<QqBotUserInfoDto?>(null);
    }
}
