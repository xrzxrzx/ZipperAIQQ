using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 官方通道的对外契约：能力声明 / 出站分流 / 不支持的能力明确报错。
/// </summary>
/// <remarks>
/// 这里**不发任何网络请求**：传输层与 API 客户端全部换成假的。
/// </remarks>
public sealed class QqBotChannelTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private const string GroupId = QqBotFixtures.GroupOpenId;

    private static QqBotOptions Options => new()
    {
        AppId = "app",
        AppSecret = "secret",
        WebSocketUrl = "wss://example.invalid/websocket",
    };

    // ─────────────────────────── 能力与身份 ───────────────────────────

    [Fact]
    public void 平台标识是QQBOT且与napcat不同()
    {
        var channel = CreateChannel(out _);

        Assert.Equal("qqbot", QqBotChannel.PlatformName);
        Assert.Equal("qqbot", channel.Platform);

        // 与 OneBot 通道的 qq 不能撞（撞了出站路由就变掷骰子）
        Assert.NotEqual("qq", channel.Platform);
    }

    [Fact]
    public void 能力声明含markdown且mention以markdown为前提()
    {
        var channel = CreateChannel(out _);

        Assert.True(channel.Capabilities.HasFlag(ChannelCapabilities.Text));
        Assert.True(channel.Capabilities.HasFlag(ChannelCapabilities.Image));
        Assert.True(channel.Capabilities.HasFlag(ChannelCapabilities.Markdown));
        Assert.True(channel.Capabilities.HasFlag(ChannelCapabilities.Reply));
        Assert.True(channel.Capabilities.HasFlag(ChannelCapabilities.Mention));
    }

    [Fact]
    public async Task 官方平台没有的能力一律明确报错()
    {
        var channel = CreateChannel(out _);

        Assert.Contains("好友", (await Assert.ThrowsAsync<NotSupportedException>(
            () => channel.GetFriendsAsync())).Message, StringComparison.Ordinal);

        Assert.Contains("群列表", (await Assert.ThrowsAsync<NotSupportedException>(
            () => channel.GetGroupsAsync())).Message, StringComparison.Ordinal);

        Assert.Contains("群成员", (await Assert.ThrowsAsync<NotSupportedException>(
            () => channel.GetGroupMembersAsync(GroupId))).Message, StringComparison.Ordinal);

        Assert.Contains("戳一戳", (await Assert.ThrowsAsync<NotSupportedException>(
            () => channel.SendPokeAsync("u", GroupId))).Message, StringComparison.Ordinal);

        Assert.Contains("签名", (await Assert.ThrowsAsync<NotSupportedException>(
            () => channel.SetSignatureAsync("hi"))).Message, StringComparison.Ordinal);

        Assert.Contains("通用 API", (await Assert.ThrowsAsync<NotSupportedException>(
            () => channel.InvokeApiAsync("get_friend_list", null))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 群信息查不到时返回null()
    {
        var channel = CreateChannel(out var api);
        api.GroupInfoResult = null;

        Assert.Null(await channel.GetGroupAsync(GroupId));
    }

    [Fact]
    public async Task 群信息映射不留编造的人数上限()
    {
        var channel = CreateChannel(out var api);
        api.GroupInfoResult = new QqBotGroupInfoDto
        {
            GroupOpenId = GroupId,
            GroupName = "机器人🤖",
            GroupMemberNum = 5,
        };
        api.BotStateResult = new QqBotBotStateDto { MemberOpenId = QqBotFixtures.SelfMemberOpenId };

        var group = await channel.GetGroupAsync(GroupId);

        Assert.NotNull(group);
        Assert.Equal("机器人🤖", group!.Name);
        Assert.Equal(5, group.MemberCount);

        // 平台不给"人数上限" → 0（未知），不编
        Assert.Equal(0, group.MaxMemberCount);
    }

    // ─────────────────────────── 出站分流 ───────────────────────────

    [Fact]
    public async Task 纯文本走msg_type0()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(TextMessage("你好"), CancellationToken.None);

        var (isGroup, openId, body) = Assert.Single(api.Sent);
        Assert.True(isGroup);
        Assert.Equal(GroupId, openId);
        Assert.Equal(QqBotMessageComposer.MsgTypeText, (int)body["msg_type"]!);
        Assert.Equal("你好", (string)body["content"]!);
    }

    [Fact]
    public async Task 带提及的文本走markdown并保留标签()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = GroupChat(),
                Segments = [new MentionSegment("MEMBER_OPENID"), new TextSegment(" 在吗")],
            },
            CancellationToken.None);

        var (_, _, body) = Assert.Single(api.Sent);
        Assert.Equal(QqBotMessageComposer.MsgTypeMarkdown, (int)body["msg_type"]!);
        Assert.Equal(string.Empty, (string)body["content"]!);

        var markdown = (string)body["markdown"]!["content"]!;
        Assert.Contains("<qqbot-at-user id=\"MEMBER_OPENID\" />", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 纯文本里的at标签被剥掉()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            TextMessage("<qqbot-at-user id=\"MEMBER_OPENID\" /> 你好"),
            CancellationToken.None);

        // 文本里带了标签 → 走 markdown（平台只在 markdown 里解析）
        var (_, _, body) = Assert.Single(api.Sent);
        Assert.Equal(QqBotMessageComposer.MsgTypeMarkdown, (int)body["msg_type"]!);
        Assert.Contains("qqbot-at-user", (string)body["markdown"]!["content"]!);
    }

    [Fact]
    public async Task 图片先转存再走msg_type7()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = GroupChat(),
                Segments = [new ImageSegment("https://example.invalid/a.png", null)],
            },
            CancellationToken.None);

        var upload = Assert.Single(api.Uploads);
        Assert.Equal(QqBotMediaUploader.FileTypeImage, upload.FileType);
        Assert.Equal("https://example.invalid/a.png", upload.Url);

        var (_, _, body) = Assert.Single(api.Sent);
        Assert.Equal(QqBotMessageComposer.MsgTypeMedia, (int)body["msg_type"]!);
        Assert.Equal("FILE_INFO", (string)body["media"]!["file_info"]!);
    }

    [Fact]
    public async Task 文本加图片拆成两条消息()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = GroupChat(),
                Segments =
                [
                    new TextSegment("看图"),
                    new ImageSegment("https://example.invalid/a.png", null),
                ],
            },
            CancellationToken.None);

        Assert.Equal(2, api.Sent.Count);
        Assert.Equal(QqBotMessageComposer.MsgTypeText, (int)api.Sent[0].Body["msg_type"]!);
        Assert.Equal(QqBotMessageComposer.MsgTypeMedia, (int)api.Sent[1].Body["msg_type"]!);
    }

    [Fact]
    public async Task 图片缺公网URL时明确报错()
    {
        var channel = CreateChannel(out var api);

        var ex = await Assert.ThrowsAsync<ContentInvalidException>(
            () => channel.SendAsync(
                new OutgoingMessage
                {
                    Chat = GroupChat(),
                    Segments = [new ImageSegment(null, "FILE_ID")],
                },
                CancellationToken.None));

        Assert.Contains("公网 URL", ex.Message, StringComparison.Ordinal);
        Assert.Empty(api.Sent);
    }

    [Fact]
    public async Task 空内容明确报错而不是静默不发()
    {
        var channel = CreateChannel(out var api);

        await Assert.ThrowsAsync<ContentInvalidException>(
            () => channel.SendAsync(
                new OutgoingMessage { Chat = GroupChat(), Segments = [] },
                CancellationToken.None));

        Assert.Empty(api.Sent);
    }

    [Fact]
    public async Task 平台不匹配时报目标非法()
    {
        var channel = CreateChannel(out var api);

        await Assert.ThrowsAsync<TargetInvalidException>(
            () => channel.SendAsync(
                new OutgoingMessage
                {
                    Chat = new ChatRef { Platform = "qq", Type = ChatType.Group, Id = "123" },
                    Segments = [new TextSegment("hi")],
                },
                CancellationToken.None));

        Assert.Empty(api.Sent);
    }

    [Fact]
    public async Task 引用用REFIDX挂到message_reference()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = GroupChat(),
                Segments = [new TextSegment("回你")],
                ReplyToMessageId = QqBotFixtures.GroupMessageRefIdx,
            },
            CancellationToken.None);

        var (_, _, body) = Assert.Single(api.Sent);
        var reference = Assert.IsType<JsonObject>(body["message_reference"]);
        Assert.Equal(QqBotFixtures.GroupMessageRefIdx, (string)reference["message_id"]!);

        // 引用锚点绝不能是消息 id
        Assert.NotEqual(QqBotFixtures.GroupMessageId, (string)reference["message_id"]!);
    }

    [Fact]
    public async Task 单聊走users路径()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = new ChatRef { Platform = QqBotChannel.PlatformName, Type = ChatType.Private, Id = "USER_OPENID" },
                Segments = [new TextSegment("hi")],
            },
            CancellationToken.None);

        var (isGroup, openId, _) = Assert.Single(api.Sent);
        Assert.False(isGroup);
        Assert.Equal("USER_OPENID", openId);
    }

    [Fact]
    public async Task 引用锚点不对时照样发出正文只是不挂引用()
    {
        var channel = CreateChannel(out var api);

        // 生产入口之一：ReplyToMessageId 被塞了消息 id（而不是 REFIDX_…）
        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = GroupChat(),
                Segments = [new TextSegment("回你")],
                ReplyToMessageId = QqBotFixtures.GroupMessageId,
            },
            CancellationToken.None);

        // 以前这里抛裸 ArgumentException（不在 Channel/Failures 家族 → SendFailureClassifier 判 Unknown），
        // 用户一条消息都收不到。现在：跳过引用、正文照发。
        var (_, _, body) = Assert.Single(api.Sent);
        Assert.Null(body["message_reference"]);
        Assert.Equal("回你", (string)body["content"]!);
    }

    // ─────────────────────────── P0-1：@ 判定不能被 bot_state 缓存改坏 ───────────────────────────

    // ═══════════════════ G8：markdown 出站（纯排版内容也要 msg_type=2） ═══════════════════

    [Fact]
    public async Task markdown段走msg_type2且content为空()
    {
        // B0 实测 + 复检 P2：纯排版内容以前一律走 msg_type=0，用户看到字面星号
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = GroupChat(),
                Segments = [new MarkdownSegment("**状态**\n- 模型：`deepseek-chat`")],
            },
            CancellationToken.None);

        var (_, _, body) = Assert.Single(api.Sent);
        Assert.Equal(QqBotMessageComposer.MsgTypeMarkdown, (int)body["msg_type"]!);

        // 协议要求：传了 markdown 时 content 必须为空串（不是 null、不是省略）
        Assert.Equal(string.Empty, (string)body["content"]!);
        Assert.Equal("**状态**\n- 模型：`deepseek-chat`", (string)body["markdown"]!["content"]!);
    }

    [Fact]
    public async Task markdown段与文本段混排时拼进同一条markdown()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = GroupChat(),
                Segments =
                [
                    new TextSegment("开头 "),
                    new MarkdownSegment("**加粗**"),
                    new TextSegment(" 结尾"),
                ],
            },
            CancellationToken.None);

        var (_, _, body) = Assert.Single(api.Sent);
        Assert.Equal(QqBotMessageComposer.MsgTypeMarkdown, (int)body["msg_type"]!);
        Assert.Equal("开头 **加粗** 结尾", (string)body["markdown"]!["content"]!);
    }

    [Fact]
    public async Task markdown段里的提及仍然转成at标签并继续走markdown()
    {
        var channel = CreateChannel(out var api);

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = GroupChat(),
                Segments =
                [
                    new MarkdownSegment("**提醒** "),
                    new MentionSegment("MEMBER_OPENID"),
                    new TextSegment(" 看一下"),
                ],
            },
            CancellationToken.None);

        var (_, _, body) = Assert.Single(api.Sent);
        Assert.Equal(QqBotMessageComposer.MsgTypeMarkdown, (int)body["msg_type"]!);
        Assert.Equal(string.Empty, (string)body["content"]!);

        var markdown = (string)body["markdown"]!["content"]!;
        Assert.Contains("<qqbot-at-user id=\"MEMBER_OPENID\" />", markdown, StringComparison.Ordinal);
        Assert.StartsWith("**提醒** ", markdown, StringComparison.Ordinal);
        Assert.EndsWith(" 看一下", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 空的markdown段明确报错而不是发一条空消息()
    {
        var channel = CreateChannel(out var api);

        await Assert.ThrowsAsync<ContentInvalidException>(
            () => channel.SendAsync(
                new OutgoingMessage
                {
                    Chat = GroupChat(),
                    Segments = [new MarkdownSegment("   ")],
                },
                CancellationToken.None));

        Assert.Empty(api.Sent);
    }

    [Fact]
    public async Task 缓存过memberOpenId之后群内at判定仍然等于SelfId()
    {
        var transport = new ScriptedTransport();

        // 真走一遍"连上 → 握手 → Identify"：需要能真的给出 token（否则循环会停在鉴权那一步）
        await using var channel = CreateChannel(
            out var api, transport, auth: new QqBotAuth(new FixedEndpoint()));

        // bot_state 一查就会把 member_openid 缓存起来（主动推送 / 告警 / 邮件都会触发）
        api.BotStateResult = new QqBotBotStateDto { MemberOpenId = QqBotFixtures.SelfMemberOpenId };

        await channel.StartAsync();
        await WaitUntilAsync(() => channel.SelfId is not null);

        // ① 缓存之前：@ 帧产生的 MentionSegment 用的是 READY 的 user.id
        await transport.PushAsync(AtFrame("AT-BEFORE"));
        var before = await ReadMessageAsync(channel);
        var mentionBefore = Assert.Single(before.Segments.OfType<MentionSegment>());
        Assert.Equal(QqBotFixtures.SelfUserId, mentionBefore.UserId);
        Assert.Equal(channel.SelfId, mentionBefore.UserId);

        // ② 触发缓存（这一步正是旧实现在此之后让 @ 永久失效的那一击）
        var state = await channel.GetBotStateAsync(GroupId);
        Assert.Equal(QqBotFixtures.SelfMemberOpenId, state!.MemberOpenId);

        // ③ 缓存之后：同一个群、同样的事件类型，MentionSegment.UserId **必须**一致
        await transport.PushAsync(AtFrame("AT-AFTER"));
        var after = await ReadMessageAsync(channel);
        var mentionAfter = Assert.Single(after.Segments.OfType<MentionSegment>());
        Assert.Equal(mentionBefore.UserId, mentionAfter.UserId);

        // 关键反例：绝不能变成 member_openid（32 位 hex ≠ 17 位 user.id）
        Assert.NotEqual(QqBotFixtures.SelfMemberOpenId, mentionAfter.UserId);
    }

    // ─────────────────────────── P1-3：传输层由通道负责释放 ───────────────────────────

    [Fact]
    public async Task 释放通道时收掉注入的传输层且不双重释放()
    {
        var transport = new FakeTransport();
        var channel = CreateChannel(out _, transport);

        await channel.DisposeAsync();

        // 传输层没进 DI 容器（Server 里是 new ClientTransport(logger)），所以必须由通道释放
        Assert.Equal(1, transport.DisposeCount);

        // 容器释放 + 外层 using 各来一次也不许双重释放（socket 已被置空）
        await channel.DisposeAsync();
        Assert.Equal(1, transport.DisposeCount);
    }

    // ─────────────────────────── P2-2：Hello 超时路径仍生效（且不把循环卡住） ───────────────────────────

    [Fact]
    public async Task 网关一直不返回Hello时按超时失败并继续退避重连()
    {
        var transport = new ScriptedTransport { SendHello = false };
        await using var channel = CreateChannel(out _, transport, OptionsWith(connectTimeoutSeconds: 1));

        await channel.StartAsync();

        // 端口（假传输）从不回 Hello → WaitHelloAsync 必须按 ConnectTimeoutSeconds 失败，
        // 上层退避循环接着重拨。若超时那一支被写坏（等不到、或把定时器留住卡死），这里永远到不了 2。
        await WaitUntilAsync(() => transport.ConnectCount >= 2, TimeSpan.FromSeconds(10));

        Assert.False(channel.IsConnected);
    }

    // ─────────────────────────── 辅助 ───────────────────────────

    private static ChatRef GroupChat() =>
        new() { Platform = QqBotChannel.PlatformName, Type = ChatType.Group, Id = GroupId };

    private static OutgoingMessage TextMessage(string text) =>
        new() { Chat = GroupChat(), Segments = [new TextSegment(text)] };

    private static QqBotOptions OptionsWith(int connectTimeoutSeconds) => new()
    {
        AppId = "app",
        AppSecret = "secret",
        WebSocketUrl = "wss://example.invalid/websocket",
        ConnectTimeoutSeconds = connectTimeoutSeconds,
    };

    /// <summary>把 <c>GROUP_AT_MESSAGE_CREATE</c> 夹具的消息 id 换掉（去重按 id，不换第二条会被当重复丢掉）。</summary>
    private static string AtFrame(string messageId) =>
        QqBotFixtures.GroupAt.Replace(QqBotFixtures.GroupMessageId, messageId, StringComparison.Ordinal);

    /// <summary>按条件轮询（不打真 sleep，也不设长超时）。</summary>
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

    /// <summary>从入站队列读一条消息（5 s 兜底，避免用例挂死）。</summary>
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

    private static QqBotChannel CreateChannel(
        out FakeApi api,
        IClientTransport? transport = null,
        QqBotOptions? options = null,
        IQqBotTokenSource? auth = null)
    {
        api = new FakeApi();

        // 故意发不出的 token 源：绝大多数用例压根不该走到"真的连网关"那一步
        auth ??= new QqBotAuth(new ThrowingEndpoint());
        var uploader = new QqBotMediaUploader(api, TimeProvider.System, Logger);

        return new QqBotChannel(
            options ?? Options,
            transport ?? new FakeTransport(),
            auth,
            api,
            uploader,
            Logger,
            TimeProvider.System);
    }

    /// <summary>通道的构造需要 token 源，但这些用例不发 WS / 不支持 WS，所以一到就炸。</summary>
    private sealed class ThrowingEndpoint : IQqBotTokenEndpoint
    {
        public Task<QqBotToken> FetchAsync(CancellationToken ct) =>
            throw new InvalidOperationException("测试不该真的去取 token");
    }

    /// <summary>会真的给出 token 的端点（只喂给"要跑完握手"的用例，仍然不发网络）。</summary>
    private sealed class FixedEndpoint : IQqBotTokenEndpoint
    {
        public Task<QqBotToken> FetchAsync(CancellationToken ct) =>
            Task.FromResult(new QqBotToken("FAKE_TOKEN", TimeSpan.FromSeconds(7200)));
    }

    /// <summary>假传输层：不连任何地址。</summary>
    private sealed class FakeTransport : IClientTransport
    {
        public Func<JsonNode, ValueTask>? EventHandler { get; set; }

        public bool IsConnected => false;

        public Task Completion => Task.CompletedTask;

        /// <summary>被释放了几次（P1-3：通道必须连带释放注入的传输层，且只释放一次）。</summary>
        public int DisposeCount { get; private set; }

        // 用显式访问器：不触发这个事件也不该产生"未使用事件"的警告
        public event Action<WebSocketTransportState>? StateChanged
        {
            add { }
            remove { }
        }

        public Task ConnectAsync(Uri uri, string? accessToken = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public void Attach(WebSocket socket)
        {
        }

        public Task SendAsync(JsonNode message) => Task.CompletedTask;

        public Task CloseAsync(WebSocketCloseStatus status) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// 会按脚本回放网关帧的传输层：连上就推 Hello（可选）与 READY，之后由用例手动推。
    /// </summary>
    /// <remarks>
    /// 这样能测到<b>真</b>的 <c>OnDispatch</c> / <c>OnReady</c> 路径（不复制一份映射逻辑进测试），
    /// 而全程不碰网络。<see cref="Completion"/> 永不自然结束 —— 连接"一直活着"，直到通道被释放。
    /// </remarks>
    private sealed class ScriptedTransport : IClientTransport
    {
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _connectCount;

        public Func<JsonNode, ValueTask>? EventHandler { get; set; }

        /// <summary>连上时要不要推 Hello（false = 模拟"网关一直不回 Hello"）。</summary>
        public bool SendHello { get; init; } = true;

        public int ConnectCount => Volatile.Read(ref _connectCount);

        public bool IsConnected => false;

        public Task Completion => _completion.Task;

        public event Action<WebSocketTransportState>? StateChanged
        {
            add { }
            remove { }
        }

        public async Task ConnectAsync(Uri uri, string? accessToken = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _connectCount);

            if (!SendHello)
            {
                return;
            }

            // 顺序有意义：READY 先把手（SelfId），业务帧才谈得上 @ 判定
            await PushAsync(QqBotFixtures.Hello);
            await PushAsync(QqBotFixtures.Ready);
        }

        public void Attach(WebSocket socket)
        {
        }

        public Task SendAsync(JsonNode message) => Task.CompletedTask;

        public Task CloseAsync(WebSocketCloseStatus status) => Task.CompletedTask;

        /// <summary>手动推一帧给通道（走它的真实帧处理路径）。</summary>
        public ValueTask PushAsync(string json) =>
            EventHandler is { } handler
                ? handler(JsonNode.Parse(json)!)
                : ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _completion.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>假 API：记录出站报文，其余返回可控值。</summary>
    private sealed class FakeApi : IQqBotApiClient
    {
        public List<(bool IsGroup, string OpenId, JsonObject Body)> Sent { get; } = [];

        public List<(bool IsGroup, string OpenId, int FileType, string Url)> Uploads { get; } = [];

        public QqBotGroupInfoDto? GroupInfoResult { get; set; }

        public QqBotBotStateDto? BotStateResult { get; set; }

        public Task<QqBotGatewayInfo> GetGatewayAsync(CancellationToken ct) =>
            Task.FromResult(new QqBotGatewayInfo { Url = "wss://example.invalid/websocket" });

        public Task<QqBotSendResponse> SendMessageAsync(
            bool isGroup, string openId, JsonObject body, CancellationToken ct)
        {
            Sent.Add((isGroup, openId, body));
            return Task.FromResult(new QqBotSendResponse { Id = "MSG_ID", RefIdx = "REFIDX_SELF" });
        }

        public Task<QqBotMediaUploadResult> UploadFileAsync(
            bool isGroup, string openId, int fileType, string url, CancellationToken ct)
        {
            Uploads.Add((isGroup, openId, fileType, url));
            return Task.FromResult(new QqBotMediaUploadResult
            {
                FileInfo = "FILE_INFO",
                FileUuid = "uuid",
                TtlSeconds = 86_400,
            });
        }

        public Task<QqBotGroupInfoDto?> GetGroupInfoAsync(string groupOpenId, CancellationToken ct) =>
            Task.FromResult(GroupInfoResult);

        public Task<QqBotBotStateDto?> GetBotStateAsync(string groupOpenId, CancellationToken ct) =>
            Task.FromResult(BotStateResult);

        public Task<QqBotUserInfoDto?> GetUserInfoAsync(string userOpenId, CancellationToken ct) =>
            Task.FromResult<QqBotUserInfoDto?>(null);
    }
}
