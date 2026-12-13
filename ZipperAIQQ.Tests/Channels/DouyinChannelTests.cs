using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Audio;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Channels;

namespace ZipperAIQQ.Tests.Channels;

/// <summary>
/// 抖音通道：帧解析、入站映射、ack 配对、分段、连接替换。
/// </summary>
/// <remarks>
/// 用假 <see cref="IDouyinConnection"/>（内存双向队列）而不是真 WebSocket：
/// 单测不连真实 sidecar（设计 §9 / 编码规范 §13）。
/// </remarks>
public sealed class DouyinChannelTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    // ─────────────────────────── 帧解析 / 入站映射 ───────────────────────────

    [Fact]
    public async Task ReceiveAsync_MalformedAndUnknownFrames_DoesNotBreakStream()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        // 坏 JSON、缺 type、未知 type、inbound 缺会话字段 —— 全部只记日志，不能打断接收流
        connection.Push("{这不是 JSON");
        connection.Push("[]");
        connection.Push(Frame("nope", new { anything = 1 }));
        connection.Push(Frame(DouyinFrameTypes.Inbound, new { type = "message.private" }));
        connection.Push(PrivateInboundFrame(threadId: "10086", messageId: "m-ok", text: "还在吗"));

        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        Assert.Equal("m-ok", message.EventId);
        Assert.True(channel.IsConnected);
    }

    [Fact]
    public async Task ReceiveAsync_HelloFrame_SetsSelfIdAndRaisesEventOnce()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        var raised = new List<string>();
        channel.SelfIdChanged += selfId => raised.Add(selfId);

        connection.Push(HelloFrame("self-1"));
        connection.Push(HelloFrame("self-1")); // 重复 hello 不应再触发
        connection.Push(PrivateInboundFrame(threadId: "10086", messageId: "m-barrier", text: "hi"));

        // 同一条连接上帧是顺序处理的：读到这条消息 ⇒ 上面两个 hello 都处理完了
        await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        Assert.Equal("self-1", channel.SelfId);
        Assert.Single(raised);
        Assert.Equal("self-1", raised[0]);
    }

    [Fact]
    public async Task ReceiveAsync_NativeGroupInbound_MapsChatSenderSegmentsAndTime()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        const long platformTime = 1_730_000_000_000;
        connection.Push(Frame(DouyinFrameTypes.Inbound, new
        {
            type = "message.group",
            threadId = "123456",
            serverMessageId = "srv-1",
            time = platformTime,
            sender = new { userId = "u-9", nickname = "小明", displayName = "小明（群昵称）" },
            content = new { kind = "text", text = "大家好" },
            mentions = new object[] { new { userId = "7007", nickname = "小红" } },
            referenceInfo = new { serverMessageId = "srv-0" },
        }));

        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        Assert.Equal("douyin", message.Chat.Platform);
        Assert.Equal(ChatType.Group, message.Chat.Type);
        Assert.Equal("123456", message.Chat.Id);
        Assert.Equal("srv-1", message.EventId);

        // 平台时间戳原样映射，不取本地时钟
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(platformTime), message.OccurredAt);

        Assert.Equal("u-9", message.Sender.UserId);
        Assert.Equal("小明", message.Sender.Nickname);
        Assert.Equal("小明（群昵称）", message.Sender.GroupCard);
        Assert.False(message.Sender.IsFriend); // 群聊里「是不是好友」事件里没有

        // 引用在最前，正文与 @ 保持原顺序
        Assert.Equal(3, message.Segments.Count);
        Assert.Equal("srv-0", Assert.IsType<ReplySegment>(message.Segments[0]).MessageId);
        Assert.Equal("大家好", Assert.IsType<TextSegment>(message.Segments[1]).Text);
        Assert.Equal("7007", Assert.IsType<MentionSegment>(message.Segments[2]).UserId);
        Assert.Equal("srv-0", message.ReplyToMessageId);
    }

    [Fact]
    public async Task ReceiveAsync_WhenDisabled_DropsInboundAndSendThrows()
    {
        // S3-F 补：客户端关掉抖音后，即使 sidecar 还连着，也不许再收 / 再发
        await using var channel = new DouyinChannel(
            new DouyinOptions { Enabled = false },
            new ChatFilter(new ChatFilterOptions(), DouyinChannel.PlatformName),
            Logger);

        var connection = new FakeDouyinConnection { Respond = AutoAck };
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(Frame(DouyinFrameTypes.Inbound, new
        {
            type = "message.private",
            threadId = "10086",
            serverMessageId = "m-disabled",
            time = 1_730_000_000_000L,
            senderUid = "u-1",
            content = new { kind = "text", text = "这条应该被丢掉" },
        }));

        // 入站被丢弃 → 读流拿不到消息（短超时断言"没东西"）
        await Assert.ThrowsAsync<TimeoutException>(
            () => ReadMessageAsync(channel, TimeSpan.FromMilliseconds(300)));

        // 出站直接拒绝，且原因说得清（不是"未连接"这种误导）
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => channel.SendAsync(Outgoing("不该发出去"), CancellationToken.None));

        Assert.Contains("已停用", ex.Message, StringComparison.Ordinal);
    }

    // ─────────────────────────── 评论通知（BUG-07） ───────────────────────────

    /// <summary>
    /// 握手之后送到 <c>comment.notice</c>：必须变成一条通知事件（这是"被 @ 有响应"的入口）。
    /// </summary>
    [Fact]
    public async Task ReceiveAsync_CommentNoticeAfterHandshake_PublishesMentionNotice()
    {
        await using var channel = CreateChannel(
            comment: new DouyinCommentOptions { NoticeEnabled = true });
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(CommentNoticeFrame());

        var notice = Assert.IsType<IncomingNotice>(
            await ReadEventAsync(channel, TimeSpan.FromSeconds(5)));

        Assert.Equal(NoticeType.DouyinCommentMention, notice.Type);
        Assert.Equal(DouyinFrameTypes.CommentNotice, notice.RawType);
        Assert.Equal("c-1", notice.RelatedMessageId);
        Assert.Equal("1234567890", notice.Actor?.UserId);
        Assert.Equal("小红", notice.Actor?.Nickname);

        // 作品 id / 评论 id 必须留在 Extra 里：否则通知只是个"有人提到了你"的哑提示
        Assert.NotNull(notice.Extra);
        Assert.Equal("i-1", notice.Extra["itemId"]);
        Assert.Equal("at", notice.Extra["kind"]);

        // 没开自动回：通知之后不许再有一条入站消息（那会让模型直接对着评论者回私信）
        await Assert.ThrowsAsync<TimeoutException>(
            () => ReadEventAsync(channel, TimeSpan.FromMilliseconds(300)));
    }

    /// <summary>没握手（driver 未确认）的连接发来的通知一律丢 —— 与入站消息同一道闸门。</summary>
    [Fact]
    public async Task ReceiveAsync_CommentNoticeWithoutHandshake_IsDropped()
    {
        await using var channel = CreateChannel(
            comment: new DouyinCommentOptions { NoticeEnabled = true });
        var connection = new FakeDouyinConnection();
        await channel.AttachAsync(connection);   // 刻意不发 hello

        connection.Push(CommentNoticeFrame());

        await Assert.ThrowsAsync<TimeoutException>(
            () => ReadEventAsync(channel, TimeSpan.FromMilliseconds(300)));
    }

    /// <summary>默认关：通知只打 debug，不进通知流（也不落库）。</summary>
    [Fact]
    public async Task ReceiveAsync_CommentNoticeWhenNoticeDisabled_IsNotPublished()
    {
        await using var channel = CreateChannel();   // Comment.NoticeEnabled 默认 false
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(CommentNoticeFrame());

        await Assert.ThrowsAsync<TimeoutException>(
            () => ReadEventAsync(channel, TimeSpan.FromMilliseconds(300)));
    }

    /// <summary>
    /// 开了「投给 Agent」但没开写能力：**只记录不回复**（写闸门没开就不许代替主人发言）。
    /// </summary>
    [Fact]
    public async Task ReceiveAsync_CommentNoticeAutoReplyWithoutWriteEnabled_RecordsOnly()
    {
        await using var channel = CreateChannel(comment: new DouyinCommentOptions
        {
            NoticeEnabled = true,
            NoticeAutoReplyEnabled = true,
            WriteEnabled = false,
        });
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(CommentNoticeFrame());

        Assert.IsType<IncomingNotice>(await ReadEventAsync(channel, TimeSpan.FromSeconds(5)));

        // 禁止：不能因为"打开了投递开关"就绕过写闸门
        await Assert.ThrowsAsync<TimeoutException>(
            () => ReadEventAsync(channel, TimeSpan.FromMilliseconds(300)));
    }

    /// <summary>两个开关都开：通知之后再来一条入站消息，正文里带作品 id（模型据此调 douyin_comment_reply）。</summary>
    [Fact]
    public async Task ReceiveAsync_CommentNoticeAutoReplyWithWriteEnabled_DeliversInboundMessage()
    {
        await using var channel = CreateChannel(comment: new DouyinCommentOptions
        {
            NoticeEnabled = true,
            NoticeAutoReplyEnabled = true,
            WriteEnabled = true,
        });
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(CommentNoticeFrame(itemId: "7400000000000000001", commentId: "7300000000000000001"));

        Assert.IsType<IncomingNotice>(await ReadEventAsync(channel, TimeSpan.FromSeconds(5)));

        var message = Assert.IsType<IncomingMessage>(
            await ReadEventAsync(channel, TimeSpan.FromSeconds(5)));

        Assert.Equal("douyin", message.Chat.Platform);
        Assert.Equal("1234567890", message.Chat.Id);
        Assert.Equal("1234567890", message.Sender.UserId);
        Assert.Contains("7400000000000000001", message.PlainText, StringComparison.Ordinal);
        Assert.Contains("7300000000000000001", message.PlainText, StringComparison.Ordinal);
        // 事件 id 派生自评论 id：同一条评论重复到达时靠唯一索引兜住，不对同一条回两次
        Assert.Equal("comment-notice:7300000000000000001", message.EventId);
    }

    [Fact]
    public async Task UpdateOptions_EnableAtRuntime_TakesEffectImmediately()
    {
        // 运行时打开：同一个通道实例，改配置后立刻能发（不必重建对象/重启服务）
        await using var channel = new DouyinChannel(new DouyinOptions { Enabled = false }, new ChatFilter(new ChatFilterOptions(), DouyinChannel.PlatformName), Logger);
        var connection = new FakeDouyinConnection { Respond = AutoAck };
        await AttachWithHandshakeAsync(channel, connection);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => channel.SendAsync(Outgoing("关着的时候"), CancellationToken.None));

        channel.UpdateOptions(new DouyinOptions { Enabled = true });

        await channel.SendAsync(Outgoing("开着的时候"), CancellationToken.None);
    }

    [Fact]
    public async Task ReceiveAsync_NonNumericMention_DegradesToTextSegment()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        // 群 @ 在 douyin-im 里要求数字 uid（设计 §10 风险 7）：非数字降级纯文本，别把整条消息弄坏
        connection.Push(Frame(DouyinFrameTypes.Inbound, new
        {
            type = "message.group",
            threadId = "123456",
            serverMessageId = "m-mention-bad",
            time = 1_730_000_000_000L,
            senderUid = "u-1",
            content = new { kind = "text", text = "看这个" },
            mentions = new object[] { new { userId = "sec_uid_abc", nickname = "小红" } },
        }));

        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        Assert.Equal(2, message.Segments.Count);
        Assert.Equal("看这个", Assert.IsType<TextSegment>(message.Segments[0]).Text);
        Assert.Equal("@小红", Assert.IsType<TextSegment>(message.Segments[1]).Text);
    }

    [Fact]
    public async Task SendAsync_NonNumericMention_DegradesToText()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection { Respond = AutoAck };
        await AttachWithHandshakeAsync(channel, connection);

        var message = new OutgoingMessage
        {
            Chat = new ChatRef { Platform = DouyinChannel.PlatformName, Type = ChatType.Group, Id = "777" },
            Segments = [new TextSegment("看这个"), new MentionSegment("sec_uid_abc")],
        };

        await channel.SendAsync(message, CancellationToken.None);

        var segments = JsonNode.Parse(Assert.Single(connection.SentFrames))!["data"]!["segments"]!.AsArray();
        Assert.Equal(2, segments.Count);
        Assert.Equal("text", segments[1]!["type"]!.GetValue<string>());
        Assert.Equal("@sec_uid_abc", segments[1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReceiveAsync_TranslatedShape_MapsSessionBackToChatId()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        // 设计 §3.3 示例形状：只有 session + chatType + segments
        connection.Push(Frame(DouyinFrameTypes.Inbound, new
        {
            session = "douyin:g555",
            chatType = "group",
            messageId = "m-1",
            sender = new { userId = "u-1", nickname = "阿花" },
            segments = new object[]
            {
                new { type = "text", text = "在吗" },
                new { type = "mention", userId = "42" },
            },
        }));

        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        Assert.Equal(ChatType.Group, message.Chat.Type);
        Assert.Equal("555", message.Chat.Id); // session 的 g 前缀被剥掉
        Assert.Equal("m-1", message.EventId);
        Assert.Equal(2, message.Segments.Count);
        Assert.Equal("42", Assert.IsType<MentionSegment>(message.Segments[1]).UserId);
    }

    [Fact]
    public async Task ReceiveAsync_VideoAndFileContent_DegradeToPlaceholderText()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(Frame(DouyinFrameTypes.Inbound, new
        {
            type = "message.private",
            threadId = "10086",
            serverMessageId = "m-video",
            time = 1_730_000_000_000,
            senderUid = "u-1",
            content = new { kind = "video" },
        }));

        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        Assert.Equal("[视频]", Assert.IsType<TextSegment>(Assert.Single(message.Segments)).Text);
        Assert.True(message.Sender.IsFriend); // 私聊 ⇒ 好友
    }

    [Fact]
    public async Task ReceiveAsync_StrangerMessage_IsDropped()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(Frame(DouyinFrameTypes.Inbound, new
        {
            type = "message.stranger",
            threadId = "999",
            serverMessageId = "m-stranger",
            content = new { kind = "text", text = "陌生人" },
        }));
        connection.Push(PrivateInboundFrame(threadId: "10086", messageId: "m-friend", text: "好友"));

        // 若陌生人不丢，这里会先读到 m-stranger
        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        Assert.Equal("m-friend", message.EventId);
    }

    // ─────────────────────────── BUG-03：入站语音转写 ───────────────────────────

    [Fact]
    public async Task ReceiveAsync_VoiceWithTranscriber_ReplacesSegmentText()
    {
        var speech = new FakeSpeechTranscriber(_ => "明天下午三点见");
        await using var channel = CreateChannel(speech: speech);
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(AudioInboundFrame("m-voice", "https://v3-web.douyinvod.com/v.m4a"));

        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        var record = Assert.IsType<RecordSegment>(Assert.Single(message.Segments));
        Assert.Equal("https://v3-web.douyinvod.com/v.m4a", record.Url);
        Assert.Equal("明天下午三点见", record.Text);
        Assert.False(string.IsNullOrEmpty(record.Transcriber), "转写成功必须标注来源");
        Assert.False(record.TranscriptionFailed);

        // 只给 URL：MessageId / FilePath 是 NapCat 那套的抓手，抖音没有
        var clip = Assert.IsType<AudioClip>(speech.LastClip);
        Assert.Equal("https://v3-web.douyinvod.com/v.m4a", clip.Url);
        Assert.Null(clip.FileId);
        Assert.Null(clip.MessageId);
        Assert.Null(clip.FilePath);
    }

    [Fact]
    public async Task ReceiveAsync_TranscriberReturnsNull_MarksFailedButStillDelivers()
    {
        var speech = new FakeSpeechTranscriber(_ => null);
        await using var channel = CreateChannel(speech: speech);
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(AudioInboundFrame("m-voice", "https://v3-web.douyinvod.com/v.m4a"));

        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        var record = Assert.IsType<RecordSegment>(Assert.Single(message.Segments));
        Assert.Null(record.Text);
        // 「试了没拿到」必须与「没试」区分开：模型据此追问一句
        Assert.True(record.TranscriptionFailed);
    }

    [Fact]
    public async Task ReceiveAsync_TranscriberThrows_MessageSurvivesAndIsMarkedFailed()
    {
        var speech = new FakeSpeechTranscriber(_ => throw new InvalidOperationException("ASR 挂了"));
        await using var channel = CreateChannel(speech: speech);
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(AudioInboundFrame("m-voice", "https://v3-web.douyinvod.com/v.m4a"));
        // 后续消息照旧能进：转写异常**不许**把接收循环带走
        connection.Push(PrivateInboundFrame(threadId: "10086", messageId: "m-after", text: "还在吗"));

        var voice = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));
        var after = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        var record = Assert.IsType<RecordSegment>(Assert.Single(voice.Segments));
        Assert.Null(record.Text);
        Assert.True(record.TranscriptionFailed);

        Assert.Equal("m-after", after.EventId);
        Assert.Equal("还在吗", Assert.IsType<TextSegment>(Assert.Single(after.Segments)).Text);
    }

    [Fact]
    public async Task ReceiveAsync_WithoutTranscriber_KeepsSegmentUntouched()
    {
        // 没接线（null）= 今天的行为：语音段照旧投递，Text 留 null 且**不是**失败
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(AudioInboundFrame("m-voice", "https://v3-web.douyinvod.com/v.m4a"));

        var message = await ReadMessageAsync(channel, TimeSpan.FromSeconds(5));

        var record = Assert.IsType<RecordSegment>(Assert.Single(message.Segments));
        Assert.Equal("https://v3-web.douyinvod.com/v.m4a", record.Url);
        Assert.Null(record.Text);
        Assert.False(record.TranscriptionFailed, "压根没试过，不许标成失败");
    }

    // ─────────────────────────── 发送 / ack 配对 ───────────────────────────

    [Fact]
    public async Task SendAsync_AckReceived_CompletesWithoutThrow()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection { Respond = AutoAck };
        await AttachWithHandshakeAsync(channel, connection);

        await channel.SendAsync(Outgoing("你好"), CancellationToken.None);

        var sent = Assert.Single(connection.SentFrames);
        var frame = JsonNode.Parse(sent)!;
        Assert.Equal("outbound", frame["type"]!.GetValue<string>());
        Assert.Equal("douyin:p10086", frame["data"]!["session"]!.GetValue<string>());
        Assert.Equal("你好", frame["data"]!["segments"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task SendAsync_NoAck_ThrowsTimeout()
    {
        await using var channel = CreateChannel(sendTimeoutMs: 50);
        var connection = new FakeDouyinConnection(); // 不回 ack
        await AttachWithHandshakeAsync(channel, connection);

        // 语义异常：连接在但这条没回 → ChannelSendFailed（可退避重试，不叫模型）
        var exception = await Assert.ThrowsAsync<ChannelSendFailedException>(
            () => channel.SendAsync(Outgoing("没人应答"), CancellationToken.None));

        Assert.Contains("ack", exception.Message);
    }

    [Fact]
    public async Task SendAsync_AckReportsFailure_ThrowsWithReason()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection
        {
            Respond = json =>
            {
                var requestId = RequestIdOf(json);
                return [Frame(DouyinFrameTypes.Ack, new { requestId, ok = false, error = "conversation-risk" })];
            },
        };
        await AttachWithHandshakeAsync(channel, connection);

        var exception = await Assert.ThrowsAsync<ChannelSendFailedException>(
            () => channel.SendAsync(Outgoing("被风控拦住"), CancellationToken.None));

        Assert.Contains("conversation-risk", exception.Message);
    }

    [Fact]
    public async Task SendAsync_WithoutConnection_Throws()
    {
        await using var channel = CreateChannel();

        // 未连接 = 通道不可用（语义异常），上层据此停手（问题记录 04 #7）
        var exception = await Assert.ThrowsAsync<ChannelUnavailableException>(
            () => channel.SendAsync(Outgoing("没连上还发"), CancellationToken.None));

        Assert.Contains("未连接", exception.Message);
    }

    [Fact]
    public async Task SendAsync_LongText_SplitsIntoOneFramePerChunk()
    {
        await using var channel = CreateChannel(maxTextLength: 10);
        var connection = new FakeDouyinConnection { Respond = AutoAck };
        await AttachWithHandshakeAsync(channel, connection);

        // 20 个字符 + 上限 10 → 两帧，各自 ≤ 10 字符
        await channel.SendAsync(Outgoing("0123456789abcdefghij"), CancellationToken.None);

        var frames = connection.SentFrames;
        Assert.Equal(2, frames.Count);

        foreach (var json in frames)
        {
            var text = JsonNode.Parse(json)!["data"]!["segments"]![0]!["text"]!.GetValue<string>();
            Assert.True(text.Length <= 10, $"分段长度 {text.Length} 超过上限");
        }

        var joined = string.Concat(frames.Select(json =>
            JsonNode.Parse(json)!["data"]!["segments"]![0]!["text"]!.GetValue<string>()));
        Assert.Equal("0123456789abcdefghij", joined);
    }

    [Fact]
    public async Task SendAsync_SegmentArray_SkipsReplyButKeepsMentionAndImage()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection { Respond = AutoAck };
        await AttachWithHandshakeAsync(channel, connection);

        var message = new OutgoingMessage
        {
            Chat = new ChatRef { Platform = DouyinChannel.PlatformName, Type = ChatType.Group, Id = "777" },
            Segments =
            [
                new ReplySegment("srv-0"),
                new TextSegment("看图"),
                new MentionSegment("12345"),
                new ImageSegment("https://example.com/a.png", null),
            ],
            ReplyToMessageId = "srv-0",
        };

        await channel.SendAsync(message, CancellationToken.None);

        var data = JsonNode.Parse(Assert.Single(connection.SentFrames))!["data"]!;
        Assert.Equal("srv-0", data["replyTo"]!.GetValue<string>());

        var segments = data["segments"]!.AsArray();
        Assert.Equal(3, segments.Count); // 引用不进 segments
        Assert.Equal("text", segments[0]!["type"]!.GetValue<string>());
        Assert.Equal("mention", segments[1]!["type"]!.GetValue<string>());
        Assert.Equal("image", segments[2]!["type"]!.GetValue<string>());
    }

    // ─────────────────────────── 连接替换 ───────────────────────────

    [Fact]
    public async Task SendAsync_MarkdownSegment_DegradesToPlainTextInsteadOfPlaceholder()
    {
        // G8：抖音没有 markdown 能力 → 必须原样当纯文本发。
        // 以前会掉进协议层的兜底分支，用户只收到一句「[不支持的消息]」，正文全丢。
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection { Respond = AutoAck };
        await AttachWithHandshakeAsync(channel, connection);

        var message = new OutgoingMessage
        {
            Chat = new ChatRef { Platform = DouyinChannel.PlatformName, Type = ChatType.Private, Id = "888" },
            Segments = [new MarkdownSegment("**状态**")],
        };

        await channel.SendAsync(message, CancellationToken.None);   // 不抛即通过一半

        var segments = JsonNode.Parse(Assert.Single(connection.SentFrames))!["data"]!["segments"]!.AsArray();
        var text = Assert.Single(segments);

        Assert.Equal("text", text!["type"]!.GetValue<string>());
        Assert.Equal("**状态**", text["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task SendAsync_MarkdownSegment_StillObeysTextLengthLimit()
    {
        // 降级成 TextSegment 的另一个好处：markdown 正文照样吃长度分帧
        await using var channel = CreateChannel(maxTextLength: 10);
        var connection = new FakeDouyinConnection { Respond = AutoAck };
        await AttachWithHandshakeAsync(channel, connection);

        var message = new OutgoingMessage
        {
            Chat = new ChatRef { Platform = DouyinChannel.PlatformName, Type = ChatType.Private, Id = "888" },
            Segments = [new MarkdownSegment("0123456789abcdefghij")],
        };

        await channel.SendAsync(message, CancellationToken.None);

        var frames = connection.SentFrames;
        Assert.Equal(2, frames.Count);

        var joined = string.Concat(frames.Select(json =>
            JsonNode.Parse(json)!["data"]!["segments"]![0]!["text"]!.GetValue<string>()));
        Assert.Equal("0123456789abcdefghij", joined);
    }

    [Fact]
    public async Task AttachAsync_SecondConnection_ClosesOldAndKeepsReceiving()
    {
        await using var channel = CreateChannel();
        var first = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, first);

        first.Push(PrivateInboundFrame(threadId: "10086", messageId: "m-1", text: "第一条"));
        Assert.Equal("m-1", (await ReadMessageAsync(channel, TimeSpan.FromSeconds(5))).EventId);

        var second = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, second); // 新连接同样要过握手（驱动闸门）

        Assert.Equal(1, first.CloseCount); // 旧连接被关闭
        Assert.True(channel.IsConnected);

        // 接收流不中断：新连接的消息照常进来
        second.Push(PrivateInboundFrame(threadId: "10086", messageId: "m-2", text: "第二条"));
        Assert.Equal("m-2", (await ReadMessageAsync(channel, TimeSpan.FromSeconds(5))).EventId);
    }

    // ─────────────────────────── 活性证据（BUG-11）───────────────────────────

    [Fact]
    public async Task ReceiveAsync_BrowserStateFrame_RefreshesLastFrameAt()
    {
        // 服务端每 25 秒发的心跳自证不了什么；browser.state（sidecar 每 60 秒推）才是真证据
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        var before = channel.LastFrameAt;
        Assert.NotNull(before);
        Assert.NotNull(channel.SilentFor);

        await Task.Delay(30);
        connection.Push(Frame(DouyinFrameTypes.BrowserState, new { page = "ok", memoryMb = 120, lastAction = "体检" }));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (channel.LastFrameAt == before && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(channel.LastFrameAt > before);
        Assert.Equal("ok", channel.BrowserState?.Page);
    }

    [Fact]
    public async Task ReceiveAsync_PongFrame_DoesNotRefreshLastFrameAt()
    {
        // sidecar 的 ping（服务端回 pong）只证明**那个进程**还活着：浏览器崩了它照样在发。
        // 拿它当活性证据 = 「页面早死了、服务端还显示已连接」，正是 BUG-11 那个假象。
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        var before = channel.LastFrameAt;
        Assert.NotNull(before);

        connection.Push(Frame(DouyinFrameTypes.Pong, new { }));
        connection.Push(Frame(DouyinFrameTypes.Ping, new { }));
        await Task.Delay(200);

        Assert.Equal(before, channel.LastFrameAt);
    }

    [Fact]
    public async Task ReceiveLoopEnded_KeepsLastFrameAtFrozenAndReportsDisconnected()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection();
        await AttachWithHandshakeAsync(channel, connection);

        connection.Push(Frame(DouyinFrameTypes.BrowserState, new { page = "ok", memoryMb = 100 }));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (channel.BrowserState is null && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.NotNull(channel.BrowserState);

        // 接收循环结束（sidecar 断开）→ IsConnected 归 false，LastFrameAt 不再前进
        await connection.CloseAsync(CancellationToken.None);

        var exited = DateTimeOffset.UtcNow.AddSeconds(5);
        while (channel.IsConnected && DateTimeOffset.UtcNow < exited)
        {
            await Task.Delay(10);
        }

        Assert.False(channel.IsConnected);

        var frozen = channel.LastFrameAt;
        await Task.Delay(200);

        Assert.Equal(frozen, channel.LastFrameAt);
    }

    // ─────────────────────────── 候选查询 ───────────────────────────

    [Fact]
    public async Task GetFriendsAsync_ResultPaired_ReturnsContacts()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection
        {
            Respond = json =>
            {
                var requestId = RequestIdOf(json);
                return
                [
                    Frame(DouyinFrameTypes.Result, new
                    {
                        requestId,
                        ok = true,
                        contacts = new object[]
                        {
                            new { userId = "u-1", nickname = "小明", remark = "同事" },
                            new { userId = "u-2", nickname = "阿花" },
                        },
                    }),
                ];
            },
        };
        await AttachWithHandshakeAsync(channel, connection);

        var contacts = await channel.GetFriendsAsync(CancellationToken.None);

        Assert.Equal(2, contacts.Count);
        Assert.Equal("u-1", contacts[0].UserId);
        Assert.Equal("同事", contacts[0].Remark);
        Assert.Equal("阿花", contacts[1].Nickname);
    }

    // ─────────────────────────── 夹具 ───────────────────────────

    // ─────────────────────────── 媒体（B4） ───────────────────────────

    [Fact]
    public async Task MediaSource_NotConnected_IsNotReadyAndSaysWhy()
    {
        await using var channel = CreateChannel();
        var media = (ZipperAIQQ.Server.Media.IDouyinMediaSource)channel;

        Assert.False(media.IsReady);
        Assert.NotEmpty(media.NotReadyReason);

        // 没连上就取媒体：抛「未连接」，而不是回空结果让上层以为「这个视频没内容」
        await Assert.ThrowsAsync<ChannelUnavailableException>(
            () => media.ResolveVideoAsync("7706296015465071715", 1_000));
    }

    [Fact]
    public async Task MediaSource_ResolveVideo_SendsItemIdAndParsesResult()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection
        {
            Respond = json => ReplyWhen(json, DouyinFrameTypes.MediaVideo, data => new
            {
                video = new
                {
                    itemId = "7706296015465071715",
                    title = "戒网瘾 测试",
                    durationMs = 28_666,
                    playUrls = new[] { "https://x/a.mp4" },
                },
            }),
        };
        await AttachWithHandshakeAsync(channel, connection);

        var media = (ZipperAIQQ.Server.Media.IDouyinMediaSource)channel;
        var info = await media.ResolveVideoAsync("7706296015465071715", 2_000);

        Assert.Equal("7706296015465071715", info.ItemId);
        Assert.Equal(28_666, info.DurationMs);
        Assert.Single(info.PlayUrls);

        // 发出去的帧必须带 itemId：sidecar 只认这个参数
        var sent = connection.SentFrames
            .Select(node => JsonNode.Parse(node))
            .First(node => node!["type"]!.GetValue<string>() == DouyinFrameTypes.MediaVideo)!;
        Assert.Equal("7706296015465071715", sent["data"]!["itemId"]!.GetValue<string>());
    }

    [Fact]
    public async Task MediaSource_CaptureFrames_SendsTimesAndDecodesJpeg()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection
        {
            Respond = json => ReplyWhen(json, DouyinFrameTypes.MediaFrames, _ => new
            {
                durationMs = 28_666,
                width = 720,
                height = 1400,
                frames = new object[]
                {
                    new { atMs = 40, jpegBase64 = Base64("one") },
                    new { atMs = 17_920, jpegBase64 = Base64("two") },
                },
            }),
        };
        await AttachWithHandshakeAsync(channel, connection);

        var media = (ZipperAIQQ.Server.Media.IDouyinMediaSource)channel;
        var frames = await media.CaptureFramesAsync(
            "7706296015465071715", [0L, 17_880L], maxWidth: 720, maxVideoBytes: 8 * 1024 * 1024, timeoutMs: 2_000);

        Assert.Equal(2, frames.Frames.Count);
        Assert.Equal(720, frames.Width);
        Assert.Equal(1, frames.Frames[1].Index);
        Assert.Equal("one", System.Text.Encoding.UTF8.GetString(frames.Frames[0].Jpeg));

        var sent = connection.SentFrames
            .Select(node => JsonNode.Parse(node))
            .First(node => node!["type"]!.GetValue<string>() == DouyinFrameTypes.MediaFrames)!;
        var times = sent["data"]!["timesMs"]!.AsArray();
        Assert.Equal(2, times.Count);
        Assert.Equal(17_880, times[1]!.GetValue<long>());
    }

    [Fact]
    public async Task MediaSource_ExtractAudio_SendsRangeAndParsesWav()
    {
        await using var channel = CreateChannel();
        var wav = FakeWav();
        var connection = new FakeDouyinConnection
        {
            Respond = json => ReplyWhen(json, DouyinFrameTypes.MediaAudio, _ => new
            {
                wav = Convert.ToBase64String(wav),
                sampleRate = 16_000,
                startMs = 0,
                endMs = 20_000,
                durationMs = 28_666,
            }),
        };
        await AttachWithHandshakeAsync(channel, connection);

        var media = (ZipperAIQQ.Server.Media.IDouyinMediaSource)channel;
        var audio = await media.ExtractAudioAsync(
            "7706296015465071715", 0, 20_000, maxVideoBytes: 8 * 1024 * 1024, timeoutMs: 2_000);

        Assert.Equal(wav.Length, audio.Wav.Length);
        Assert.Equal(16_000, audio.SampleRate);
        Assert.Equal(20_000, audio.EndMs);
        Assert.Equal(28_666, audio.DurationMs);

        var sent = connection.SentFrames
            .Select(node => JsonNode.Parse(node))
            .First(node => node!["type"]!.GetValue<string>() == DouyinFrameTypes.MediaAudio)!;
        Assert.Equal(20_000, sent["data"]!["endMs"]!.GetValue<long>());
    }

    [Fact]
    public async Task MediaSource_SidecarError_ThrowsWithItsReason()
    {
        await using var channel = CreateChannel();
        var connection = new FakeDouyinConnection
        {
            // sidecar 的真实失败形状：{ok:false, error:"…", code:"resolve"}
            Respond = json => ReplyWhen(json, DouyinFrameTypes.MediaVideo, _ => new { }, ok: false, error: "视频已删除或私密"),
        };
        await AttachWithHandshakeAsync(channel, connection);

        var media = (ZipperAIQQ.Server.Media.IDouyinMediaSource)channel;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => media.ResolveVideoAsync("7706296015465071715", 2_000));

        Assert.Contains("视频已删除或私密", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>按帧类型回一条 <c>result</c>（模拟 sidecar）。不是目标帧就什么都不回。</summary>
    private static IEnumerable<string> ReplyWhen(
        string json,
        string expectedType,
        Func<JsonObject, object> build,
        bool ok = true,
        string? error = null)
    {
        var frame = JsonNode.Parse(json)!.AsObject();
        if (frame["type"]!.GetValue<string>() != expectedType)
        {
            return [];
        }

        var requestId = RequestIdOf(json);
        var data = JsonSerializer.SerializeToNode(build(frame))!.AsObject();
        data["requestId"] = requestId;
        data["ok"] = ok;
        data["error"] = error;

        return [Frame(DouyinFrameTypes.Result, data)];
    }

    private static string Base64(string text) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));

    private static byte[] FakeWav(int dataBytes = 320)
    {
        var wav = new byte[44 + dataBytes];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        System.Text.Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        System.Text.Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.GetBytes(dataBytes).CopyTo(wav, 40);
        return wav;
    }

    private static DouyinChannel CreateChannel(
        int sendTimeoutMs = 2_000,
        int queryTimeoutMs = 1_000,
        int maxTextLength = 16_000,
        ISpeechTranscriber? speech = null,
        DouyinCommentOptions? comment = null) =>
        new(
            new DouyinOptions
            {
                Enabled = true,
                SendTimeoutMs = sendTimeoutMs,
                QueryTimeoutMs = queryTimeoutMs,
                MaxTextLength = maxTextLength,
                // 评论通知的两个开关默认关（BUG-07）：用例按需显式打开，别让默认值偷偷变
                Comment = comment ?? new DouyinCommentOptions(),
            },
            // 会话过滤与 QQ 同一套：空名单 = 全部放行（各用例默认走放行分支）
            new ChatFilter(new ChatFilterOptions(), DouyinChannel.PlatformName),
            Logger,
            speech);

    /// <summary>
    /// 接入 + 握手。
    /// </summary>
    /// <remarks>
    /// 2026-11-20 起通道有**驱动闸门**：没过 <c>hello</c> 的连接投递的入站帧会被丢弃
    /// （否则冒名 sidecar 抢在挥手之前发一帧就能进模型）。所以用例要先握手 ——
    /// 真机上 sidecar 连上第一件事就是发 hello，这个前提与线上一致。
    /// </remarks>
    private static async Task AttachWithHandshakeAsync(DouyinChannel channel, FakeDouyinConnection connection)
    {
        await channel.AttachAsync(connection);
        connection.Push(HelloFrame("self-bootstrap"));

        // **屏障**：hello 是"投递"不是"已处理"。不等它处理完，用例在 attach 之后才订阅
        // <c>SelfIdChanged</c> 时就可能收到握手帧引发的事件 → 断言个数漂移（2026-11-20 实测红）。
        // 这里轮询 selfId 等到位（hello 的副作用），**不靠投递入站**：有的用例 Enabled=false，
        // 入站会被丢弃，拿它当屏障会假超时。
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (channel.SelfId is null && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.NotNull(channel.SelfId);
    }

    /// <summary>拼一帧：<c>{type, time, data}</c>。</summary>
    private static string Frame(string type, object data) =>
        JsonSerializer.Serialize(new { type, time = 1_730_000_000_000L, data });

    private static string HelloFrame(string selfId) =>
        Frame(DouyinFrameTypes.Hello, new
        {
            version = "1",
            platform = "douyin",
            selfId,

            // B7（2026-11-28）把 douyin.driver 默认翻成 web，这里跟着带 driver：
            // 不带 driver 会按老 sidecar（im）处理，与默认值不匹配 → 握手被拒
            // （driver 匹配/不匹配本身由 DouyinWebDriverTests 专门覆盖）
            driver = DouyinDriver.Web,
            capabilities = new[] { "text", "image", "mention", "reply" },
        });

    private static string PrivateInboundFrame(string threadId, string messageId, string text) =>
        Frame(DouyinFrameTypes.Inbound, new
        {
            type = "message.private",
            threadId,
            serverMessageId = messageId,
            time = 1_730_000_000_000L,
            senderUid = "u-1",
            senderNickname = "小明",
            content = new { kind = "text", text },
        });

    /// <summary>一条 <c>comment.notice</c> 帧（形状与 sidecar 的 <c>toCommentNoticeFrame</c> 一致）。</summary>
    private static string CommentNoticeFrame(
        string commentId = "c-1",
        string itemId = "i-1",
        string kind = "at",
        string text = "提到了你：@机器人 测试",
        string? fromUid = "1234567890") =>
        Frame(DouyinFrameTypes.CommentNotice, new
        {
            kind,
            commentId,
            itemId,
            fromUid,
            fromNickname = "小红",
            text,
            noticeId = "n-1",
        });

    /// <summary>原生形状的语音入站帧（<c>content.kind = "audio"</c> + 地址）。</summary>
    private static string AudioInboundFrame(string messageId, string url) =>
        Frame(DouyinFrameTypes.Inbound, new
        {
            type = "message.private",
            threadId = "10086",
            serverMessageId = messageId,
            time = 1_730_000_000_000L,
            senderUid = "u-1",
            senderNickname = "小明",
            content = new { kind = "audio", url },
        });

    /// <summary>假的转写器：只按给定函数返回 / 抛，不碰网络。</summary>
    private sealed class FakeSpeechTranscriber(Func<AudioClip, string?> handler) : ISpeechTranscriber
    {
        /// <summary>最近一次收到的片段（断言"只给 URL"用）。</summary>
        public AudioClip? LastClip { get; private set; }

        public bool IsAvailable { get; init; } = true;

        public Task<string?> TranscribeAsync(AudioClip clip, CancellationToken ct = default)
        {
            LastClip = clip;
            return Task.FromResult(handler(clip));
        }
    }

    /// <summary>任何 outbound / query 帧都回一个成功 ack。</summary>
    private static IEnumerable<string> AutoAck(string json)
    {
        var frame = JsonNode.Parse(json)!;
        if (frame["type"]!.GetValue<string>() != DouyinFrameTypes.Outbound)
        {
            return [];
        }

        return [Frame(DouyinFrameTypes.Ack, new { requestId = RequestIdOf(json), ok = true, error = (string?)null })];
    }

    private static string RequestIdOf(string json) =>
        JsonNode.Parse(json)!["data"]!["requestId"]!.GetValue<string>();

    private static OutgoingMessage Outgoing(string text) => new()
    {
        Chat = new ChatRef { Platform = DouyinChannel.PlatformName, Type = ChatType.Private, Id = "10086" },
        Segments = [new TextSegment(text)],
    };

    /// <summary>从通道路的事件流里读下一条消息（超时即失败）。</summary>
    private static async Task<IncomingMessage> ReadMessageAsync(DouyinChannel channel, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await foreach (var inboundEvent in channel.ReceiveAsync(cts.Token))
            {
                if (inboundEvent is IncomingMessage message)
                {
                    return message;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"等待抖音入站消息超时（{timeout.TotalSeconds:0.#}s）。");
        }

        throw new InvalidOperationException("抖音事件流已结束，等不到消息。");
    }

    /// <summary>
    /// 从通道路的事件流里读下一条**任意**入站事件（消息或通知；超时即失败）。
    /// </summary>
    /// <remarks>
    /// 通知类用例不能用 <see cref="ReadMessageAsync"/>：它会把通知跳过继续等，
    /// 于是"通知有没有发出来"永远测不到（超时与丢弃长得一模一样）。
    /// </remarks>
    private static async Task<InboundEvent> ReadEventAsync(DouyinChannel channel, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await foreach (var inboundEvent in channel.ReceiveAsync(cts.Token))
            {
                return inboundEvent;
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"等待抖音入站事件超时（{timeout.TotalSeconds:0.#}s）。");
        }

        throw new InvalidOperationException("抖音事件流已结束，等不到事件。");
    }

    /// <summary>假的 sidecar 连接：内存双向队列 + 可编程应答。</summary>
    private sealed class FakeDouyinConnection : IDouyinConnection
    {
        private readonly System.Threading.Channels.Channel<string> _incoming =
            System.Threading.Channels.Channel.CreateUnbounded<string>();

        private readonly object _sync = new();
        private readonly List<string> _sent = [];
        private int _closed;

        /// <summary>收到一帧时返回要回推的帧（模拟 sidecar 的 ack / result）。</summary>
        public Func<string, IEnumerable<string>>? Respond { get; init; }

        public int CloseCount { get; private set; }

        public IReadOnlyList<string> SentFrames
        {
            get
            {
                lock (_sync)
                {
                    return _sent.ToArray();
                }
            }
        }

        public Task SendAsync(string json, CancellationToken ct)
        {
            if (Volatile.Read(ref _closed) == 1)
            {
                throw new InvalidOperationException("连接已关闭");
            }

            lock (_sync)
            {
                _sent.Add(json);
            }

            if (Respond is { } respond)
            {
                foreach (var reply in respond(json))
                {
                    Push(reply);
                }
            }

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReceiveAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var frame in _incoming.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return frame;
            }
        }

        public Task CloseAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                CloseCount++;
            }

            _incoming.Writer.TryComplete();
            return Task.CompletedTask;
        }

        /// <summary>把一帧塞进"sidecar → Server"方向。</summary>
        public void Push(string json) => _incoming.Writer.TryWrite(json);
    }
}
