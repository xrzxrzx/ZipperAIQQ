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

    // ─────────────────────────── 辅助 ───────────────────────────

    private static ChatRef GroupChat() =>
        new() { Platform = QqBotChannel.PlatformName, Type = ChatType.Group, Id = GroupId };

    private static OutgoingMessage TextMessage(string text) =>
        new() { Chat = GroupChat(), Segments = [new TextSegment(text)] };

    private static QqBotChannel CreateChannel(out FakeApi api)
    {
        api = new FakeApi();

        var auth = new QqBotAuth(new ThrowingEndpoint());
        var uploader = new QqBotMediaUploader(api, TimeProvider.System, Logger);

        return new QqBotChannel(
            Options, new FakeTransport(), auth, api, uploader, Logger, TimeProvider.System);
    }

    /// <summary>通道的构造需要 token 源，但这些用例不发 WS / 不支持 WS，所以一到就炸。</summary>
    private sealed class ThrowingEndpoint : IQqBotTokenEndpoint
    {
        public Task<QqBotToken> FetchAsync(CancellationToken ct) =>
            throw new InvalidOperationException("测试不该真的去取 token");
    }

    /// <summary>假传输层：不连任何地址。</summary>
    private sealed class FakeTransport : IClientTransport
    {
        public Func<JsonNode, ValueTask>? EventHandler { get; set; }

        public bool IsConnected => false;

        public Task Completion => Task.CompletedTask;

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

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
