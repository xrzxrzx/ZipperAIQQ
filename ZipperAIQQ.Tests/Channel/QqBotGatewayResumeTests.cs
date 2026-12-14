using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 网关会话恢复（<c>op=6</c> Resume）：**帧序列**是唯一可信的证据。
/// </summary>
/// <remarks>
/// <para>
/// 背景（生产日志已定因，不在此重查）：平台每 32~119 分钟发一次 <c>op=7</c> 要求重连（会话轮换），
/// 旧实现每次都当新会话重新 Identify —— 断连那两秒里推的事件不补发。修法：记住 READY 的
/// <c>session_id</c> + 最后一条 <c>s</c>，重连首帧改发 <c>op=6</c>。
/// </para>
/// <para>
/// 这里走的是**公开面**（<see cref="QqBotChannel.StartAsync"/> + 假传输层），
/// 所以断言落在"通道实际发出的帧"上，而不是内部字段 —— 会话是否真的恢复，看帧序列就够了。
/// </para>
/// </remarks>
public sealed class QqBotGatewayResumeTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    /// <summary>READY 夹具里的会话 id（<c>d.session_id</c>）。</summary>
    private const string SessionId = "26bf041d-cfe7-4e47-92c8-548bcc5a34f9";

    /// <summary>op=7：平台要求重连（实测帧形状，<c>s</c>/<c>t</c>/<c>d</c> 全 null）。</summary>
    private const string ReconnectFrame = """{"op":7,"s":null,"t":null,"d":null}""";

    /// <summary>op=0 RESUME 成功的 dispatch（正常形状是空 <c>d</c>）。</summary>
    private const string ResumedFrame = """{"op":0,"s":null,"t":"RESUMED","d":{}}""";

    private static QqBotOptions Options => new()
    {
        AppId = "app",
        AppSecret = "secret",
        WebSocketUrl = "wss://example.invalid/websocket",
    };

    // ─────────────────────────── 首次连接 ───────────────────────────

    [Fact]
    public async Task 首次连接没有会话凭据时直接Identify不发Resume()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await channel.StartAsync();

        await WaitUntilAsync(() => transport.FrameCount(0) >= 1);

        var first = transport.Frame(0, 0)!;
        Assert.Equal(2, Op(first));

        // Identify 里不该出现 Resume 才有的字段
        var d = Assert.IsType<JsonObject>(first["d"]);
        Assert.Null(d["session_id"]);
        Assert.Null(d["seq"]);
    }

    // ─────────────────────────── 可恢复重连 ───────────────────────────

    [Fact]
    public async Task 有会话凭据时重连首帧是Resume且带上session与seq()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await StartAndRecordSessionAsync(channel, transport);

        // 平台要求重连（op=7，正常轮换）
        await transport.PushAsync(ReconnectFrame);

        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(10));

        var first = transport.Frame(1, 0)!;
        Assert.Equal(6, Op(first));

        var d = Assert.IsType<JsonObject>(first["d"]);
        Assert.Equal(SessionId, (string?)d["session_id"]);

        // READY 的 s=1、C2C 的 s=2 → seq 必须接在 2 上（平台从 3 开始补发）
        Assert.Equal(2L, (long)d["seq"]!);

        // 鉴权串与 Identify 同源（非空即可，不可能为空白）
        Assert.False(string.IsNullOrWhiteSpace((string?)d["token"]));
    }

    [Fact]
    public async Task 回RESUMED后不再发Identify且事件照常入队()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await StartAndRecordSessionAsync(channel, transport);
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(10));

        await transport.PushAsync(ResumedFrame);

        // RESUMED 不是业务事件：如果它漏给了下游，队列里第一条会变成 Unknown 通知，
        // 下面这条 ReadMessageAsync 的 IsType<IncomingMessage> 会当场失败。
        await transport.PushAsync(AfterResumeFrame());

        // 第一条是握手期（conn 0）那条业务帧，第二条才是恢复之后进来的
        var duringHandshake = await ReadMessageAsync(channel);
        Assert.Equal("测试", ((TextSegment)duringHandshake.Segments[0]).Text);

        var afterResume = await ReadMessageAsync(channel);
        Assert.Equal("恢复后", ((TextSegment)afterResume.Segments[0]).Text);

        // 恢复成功 → 这条连接上不许再出现 Identify（那就是"新会话"，本次要修的病）
        Assert.DoesNotContain(transport.Frames(1), frame => Op(frame) == 2);
    }

    [Fact]
    public async Task Resume被拒时在同一条连接上补发Identify()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await StartAndRecordSessionAsync(channel, transport);
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(10));

        // op=9：会话已失效（实测帧形状 d=false）
        await transport.PushAsync(QqBotFixtures.InvalidSession);

        await WaitUntilAsync(() => transport.FrameCount(1) >= 2);

        // 帧序列：Resume → Identify，而且**都在同一条连接上**（没有退避重连）
        Assert.Equal(new[] { 6, 2 }, transport.Frames(1).Select(Op).ToArray());
        Assert.Equal(2, transport.ConnectionCount);
    }

    // ─────────────────────────── Resume 无响应（真机行为） ───────────────────────────

    /// <summary>
    /// 真机就是这个样子：Resume 发出去，平台**什么都不回**（22 次 op=7 无一例外）。
    /// </summary>
    /// <remarks>
    /// 旧实现在这里等满 10 s 再抛 <c>ChannelUnavailableException</c> → 上层退避 → 整条重连
    /// （实测空窗 17 秒）。现在的写法：等一个短窗口 → 判定"网关不说话" → <b>同一条连接</b>补发 Identify，
    /// 不抛异常、不断连接。
    /// </remarks>
    [Fact]
    public async Task Resume无响应时不抛异常且在同一条连接上补发Identify()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await StartAndRecordSessionAsync(channel, transport);
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(10));
        Assert.Equal(6, Op(transport.Frame(1, 0)!));

        // 之后**什么都不回**：等通道自己判断出"无响应"并补发 Identify
        await WaitUntilAsync(() => transport.FrameCount(1) >= 2, TimeSpan.FromSeconds(10));

        // 帧序列：op=6 Resume → op=2 Identify，都在第 2 条连接上
        Assert.Equal(new[] { 6, 2 }, transport.Frames(1).Select(Op).ToArray());

        // 没有退避重连（异常路径会让 ConnectionCount 变成 3）：证明它是"就地改路"，不是"抛出去重连"
        Assert.Equal(2, transport.ConnectionCount);
    }

    /// <summary>
    /// 一旦证实这个网关不认 Resume，后续重连**直接 Identify**（连那 2 秒探测都不花）。
    /// </summary>
    /// <remarks>
    /// 这条用例必须先把会话重新建立起来（READY + 一条 dispatch 把 seq 推上去），否则
    /// "不发 op=6" 可能只是因为手里没凭据，测不出 <c>ResumeUnsupported</c> 这道判据。
    /// </remarks>
    [Fact]
    public async Task Resume被证明无响应之后的重连直接Identify()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await StartAndRecordSessionAsync(channel, transport);

        // 第一次 op=7：Resume 无响应 → 同连接补发 Identify（帧序列 6 → 2）
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(1) >= 2, TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { 6, 2 }, transport.Frames(1).Select(Op).ToArray());

        // Identify 之后平台照常回 READY，再来一条业务帧：凭据与 seq 又齐了
        await transport.PushAsync(QqBotFixtures.Ready);
        await transport.PushAsync(QqBotFixtures.C2c);

        // 第二次 op=7：这次凭据齐全，但网关已被证明不认 Resume → 首帧必须是 Identify
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(2) >= 1, TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { 2 }, transport.Frames(2).Select(Op).ToArray());
        Assert.DoesNotContain(transport.Frames(2), frame => Op(frame) == 6);
    }

    /// <summary>
    /// <c>op=9</c> 是"会话过期"，**不是**"网关不支持 Resume"：下一次重连仍然该先试 <c>op=6</c>。
    /// </summary>
    /// <remarks>这条是防止把两条语义混成一个标记（混了就等于永久放弃 Resume）。</remarks>
    [Fact]
    public async Task 会话过期走op9时不标记Resume不支持()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await StartAndRecordSessionAsync(channel, transport);

        // op=6 → 平台回 op=9 → 同连接补发 op=2
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(10));
        await transport.PushAsync(QqBotFixtures.InvalidSession);
        await WaitUntilAsync(() => transport.FrameCount(1) >= 2);
        Assert.Equal(new[] { 6, 2 }, transport.Frames(1).Select(Op).ToArray());

        await transport.PushAsync(QqBotFixtures.Ready);
        await transport.PushAsync(QqBotFixtures.C2c);

        // 下一次 op=7：仍然先发 Resume（op=9 不该被记成"不支持续会话"）
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(2) >= 1, TimeSpan.FromSeconds(10));

        Assert.Equal(6, Op(transport.Frame(2, 0)!));
    }

    /// <summary>
    /// 等待 Resume 结果时 socket 断了：等待必须**立刻结束**，不当成"无响应"、也不在白等窗口里耗着。
    /// </summary>
    /// <remarks>
    /// 假的传输层直接完成 <c>Completion</c> 来模拟断线（不必真等窗口），
    /// 观测点是 <c>StopAsync</c> 把 <see cref="RecordingTransport.EventHandler"/> 置空 ——
    /// 它只在 <c>ConnectAsync</c> 返回之后才会发生，所以"置空得快"就等于"等待结束得快"。
    /// </remarks>
    [Fact]
    public async Task Resume等待期间传输层关闭时等待立即结束()
    {
        var transport = new RecordingTransport();
        await using var channel = CreateChannel(transport);

        await StartAndRecordSessionAsync(channel, transport);
        await transport.PushAsync(ReconnectFrame);
        await WaitUntilAsync(() => transport.FrameCount(1) >= 1, TimeSpan.FromSeconds(10));
        Assert.Equal(6, Op(transport.Frame(1, 0)!));
        Assert.NotNull(transport.EventHandler);

        // 平台不回结果，连接自己断了
        var watch = Stopwatch.StartNew();
        await transport.ResetAsync();

        // 1.5 s 是**故意**卡在等待窗口（2 s）以内的：真没做到"断线即醒"，这里就会等不到
        var ended = await SpinUntilAsync(() => transport.EventHandler is null, TimeSpan.FromSeconds(1.5));
        watch.Stop();

        Assert.True(ended, $"等待没有随传输层关闭结束（已过 {watch.ElapsedMilliseconds} ms）");

        // 断掉的 socket 上不该再补发 Identify（那是"无响应"分支才做的事）
        Assert.Equal(new[] { 6 }, transport.Frames(1).Select(Op).ToArray());
    }

    // ─────────────────────────── 辅助 ───────────────────────────

    /// <summary>
    /// 走完第一次连接：Identify → READY（记下 session_id）→ 一条业务事件（把 seq 推到 2）。
    /// </summary>
    private static async Task StartAndRecordSessionAsync(
        QqBotChannel channel, RecordingTransport transport)
    {
        await channel.StartAsync();
        await WaitUntilAsync(() => transport.FrameCount(0) >= 1);
        Assert.Equal(2, Op(transport.Frame(0, 0)!));

        await transport.PushAsync(QqBotFixtures.Ready);
        await WaitUntilAsync(() => channel.SelfId is not null);

        // s=2 的业务帧：Resume 的 seq 必须接在它后面
        await transport.PushAsync(QqBotFixtures.C2c);
    }

    /// <summary>Resume 之后新来的一条单聊消息（id 与正文都换掉：id 变了才不会被去重丢掉）。</summary>
    private static string AfterResumeFrame() =>
        QqBotFixtures.C2c
            .Replace(
                "ROBOT1.0_MDlCHbADngdtw9fb4Twd0HoVe9zlekojyccJIOFsQe3XMVoy.tGWwOMDBs2ajVlZ1DCa.6pBaDxDUGZ7Pp7lOr3ngGb.Wl-sLP-ZQpRmBmM!",
                "ROBOT1.0_AFTER-RESUME",
                StringComparison.Ordinal)
            .Replace("\"content\":\"测试\"", "\"content\":\"恢复后\"", StringComparison.Ordinal);

    private static int Op(JsonObject frame) => (int)frame["op"]!;

    /// <summary>按条件轮询（与 <c>QqBotChannelTests</c> 同一口径，不打长 sleep）。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        if (await SpinUntilAsync(condition, timeout ?? TimeSpan.FromSeconds(5)))
        {
            return;
        }

        Assert.Fail("等不到预期状态（超时）");
    }

    /// <summary>按条件轮询；到点返回 <c>false</c>（要自己判"多久之内必须成立"的用例用它）。</summary>
    private static async Task<bool> SpinUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    private static async Task<IncomingMessage> ReadMessageAsync(QqBotChannel channel)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            await foreach (var evt in channel.ReceiveAsync(cts.Token))
            {
                return Assert.IsType<IncomingMessage>(evt);
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("5 s 内没有等到入站消息");
        }

        Assert.Fail("入站队列已关闭");
        return null!;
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
    /// 记录帧而不是记录内部状态：Resume 的全部可观测事实就是"发了什么、顺序如何"。
    /// <see cref="IResettableTransport"/> 必须实现 —— 通道在 op=7 后靠 <c>ResetAsync</c> 结束旧连接。
    /// </remarks>
    private sealed class RecordingTransport : IClientTransport, IResettableTransport
    {
        private readonly object _gate = new();
        private readonly List<List<JsonObject>> _connections = [];
        private TaskCompletionSource? _completion;
        private volatile bool _connected;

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

            // Hello 必须由传输层在连上时推（与真实实现一致），Identify / Resume 由会话自己发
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

        private static int Op(JsonObject frame) => (int)frame["op"]!;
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
