using System.Text.Json.Nodes;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.QqBot;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 官方网关事件 → 平台无关模型。
/// </summary>
/// <remarks>
/// 全部用**真实报文**驱动（<see cref="QqBotFixtures"/>）。这里最容易漏的三条：
/// ① 图片 / 语音的 <c>content</c> 是空串（只看 content 会把它们全吞掉）；
/// ② 引用锚点是 <c>REFIDX_…</c> 而不是消息 id；
/// ③ 机器人自己的消息必须丢掉（否则自激）。
/// </remarks>
public sealed class QqBotEventMapperTests
{
    private const string Platform = QqBotChannel.PlatformName;

    private static JsonNode Frame(string json) => JsonNode.Parse(json)!;

    [Theory]
    [InlineData("Hello")]
    [InlineData("HeartbeatAck")]
    [InlineData("Ready")]
    [InlineData("InvalidSession")]
    public void 非业务帧不产生入站事件(string fixture)
    {
        var json = fixture switch
        {
            "Hello" => QqBotFixtures.Hello,
            "HeartbeatAck" => QqBotFixtures.HeartbeatAck,
            "Ready" => QqBotFixtures.Ready,
            _ => QqBotFixtures.InvalidSession,
        };

        Assert.Null(QqBotEventMapper.Map(Frame(json), Platform));
    }

    [Fact]
    public void 单聊文本映射成私聊消息()
    {
        var evt = QqBotEventMapper.Map(Frame(QqBotFixtures.C2c), Platform);

        var message = Assert.IsType<IncomingMessage>(evt);
        Assert.Equal(Platform, message.Chat.Platform);
        Assert.Equal(ChatType.Private, message.Chat.Type);
        Assert.Equal("5B07FB870B26AEB0BFF67D5B894AFAFE", message.Chat.Id);
        Assert.Equal("5B07FB870B26AEB0BFF67D5B894AFAFE", message.Sender.UserId);
        Assert.Equal("拉链", message.Sender.Nickname);
        Assert.Equal("测试", message.PlainText);
        Assert.Equal("2026-12-11T01:48:27+08:00", message.OccurredAt.ToString("yyyy-MM-ddTHH:mm:sszzz"));

        // 消息 id（去重 / 被动回复的 msg_id）与引用锚点是两个东西
        Assert.Equal(
            "ROBOT1.0_MDlCHbADngdtw9fb4Twd0HoVe9zlekojyccJIOFsQe3XMVoy.tGWwOMDBs2ajVlZ1DCa.6pBaDxDUGZ7Pp7lOr3ngGb.Wl-sLP-ZQpRmBmM!",
            message.EventId);
    }

    [Fact]
    public void 群消息保留群角色与群名片()
    {
        var evt = QqBotEventMapper.Map(Frame(QqBotFixtures.GroupText), Platform);

        var message = Assert.IsType<IncomingMessage>(evt);
        Assert.Equal(ChatType.Group, message.Chat.Type);
        Assert.Equal(QqBotFixtures.GroupOpenId, message.Chat.Id);
        Assert.Equal("owner", message.Sender.GroupRole);
        Assert.Equal("拉链", message.Sender.GroupCard);
        Assert.False(message.Sender.IsFriend);

        // 群主/管理员判定是免费拿到的（实测 author.member_role）
        Assert.EndsWith("（群主）", message.Sender.DisplayName, StringComparison.Ordinal);
    }

    [Fact]
    public void 图片消息的content是空串但不被丢弃()
    {
        // ⚠️ 这就是"用 content 判空会吞掉所有图片语音"那条坑
        var evt = QqBotEventMapper.Map(Frame(QqBotFixtures.GroupImage), Platform);

        var message = Assert.IsType<IncomingMessage>(evt);
        var image = Assert.Single(message.Segments.OfType<ImageSegment>());
        Assert.NotNull(image.Url);
        Assert.Contains("multimedia.nt.qq.com.cn", image.Url!, StringComparison.Ordinal);
        Assert.Equal("92C493E1777EF13041306DB7FE5B441F.jpg", image.FileId);
        Assert.Equal(string.Empty, message.PlainText);
    }

    [Fact]
    public void 语音消息直给转写与WAV地址()
    {
        var evt = QqBotEventMapper.Map(Frame(QqBotFixtures.GroupVoice), Platform);

        var message = Assert.IsType<IncomingMessage>(evt);
        var record = Assert.Single(message.Segments.OfType<RecordSegment>());
        Assert.Equal("你好你好你好你好。", record.Text);
        Assert.Contains("voice_wav_url", QqBotFixtures.GroupVoice, StringComparison.Ordinal);
        Assert.EndsWith(".wav", record.Url!, StringComparison.Ordinal);
        Assert.Equal("qqbot", record.Transcriber);
        Assert.False(record.TranscriptionFailed);
    }

    [Fact]
    public void at消息带上指向自己的提及片段()
    {
        var evt = QqBotEventMapper.Map(Frame(QqBotFixtures.GroupAt), Platform, QqBotFixtures.SelfMemberOpenId);

        var message = Assert.IsType<IncomingMessage>(evt);
        var mention = Assert.Single(message.Segments.OfType<MentionSegment>());
        Assert.Equal(QqBotFixtures.SelfMemberOpenId, mention.UserId);
        Assert.Equal("测试", message.PlainText);
    }

    [Fact]
    public void 拿不到自身身份时不编一个提及片段()
    {
        var evt = QqBotEventMapper.Map(Frame(QqBotFixtures.GroupAt), Platform);

        var message = Assert.IsType<IncomingMessage>(evt);
        Assert.Empty(message.Segments.OfType<MentionSegment>());
    }

    [Fact]
    public void 机器人自己的消息被丢弃()
    {
        var json = QqBotFixtures.GroupText.Replace("\"bot\":false", "\"bot\":true", StringComparison.Ordinal);

        Assert.Null(QqBotEventMapper.Map(Frame(json), Platform));
    }

    [Fact]
    public void 空内容且无附件的事件被丢弃()
    {
        var json = QqBotFixtures.GroupText.Replace("\"content\":\"测试\"", "\"content\":\"\"", StringComparison.Ordinal);

        Assert.Null(QqBotEventMapper.Map(Frame(json), Platform));
    }

    [Fact]
    public void 引用锚点用REFIDX而不是消息id()
    {
        var evt = QqBotEventMapper.Map(Frame(QqBotFixtures.GroupText), Platform);

        var message = Assert.IsType<IncomingMessage>(evt);
        Assert.NotNull(message.ReplyToMessageId);
        Assert.StartsWith("REFIDX_", message.ReplyToMessageId!, StringComparison.Ordinal);
        Assert.Equal(QqBotFixtures.GroupMessageRefIdx, message.ReplyToMessageId);

        // 关键反例：不能拿消息 id 当引用锚点
        Assert.NotEqual(message.EventId, message.ReplyToMessageId);
        Assert.Equal(QqBotFixtures.GroupMessageId, message.EventId);
    }

    [Fact]
    public void 入群退群映射到既有通知类型()
    {
        var added = Assert.IsType<IncomingNotice>(
            QqBotEventMapper.Map(Frame(QqBotFixtures.GroupMemberAdd), Platform));
        Assert.Equal(NoticeType.GroupIncrease, added.Type);
        Assert.Equal(QqBotFixtures.GroupOpenId, added.Chat.Id);

        // 入群事件的"操作者"是进群的那个人（op_member_openid），放在 Target 侧
        Assert.Equal("5B07FB870B26AEB0BFF67D5B894AFAFE", Assert.IsType<SenderInfo>(added.Target).UserId);

        var removed = Assert.IsType<IncomingNotice>(
            QqBotEventMapper.Map(Frame(QqBotFixtures.GroupMemberRemove), Platform));
        Assert.Equal(NoticeType.GroupDecrease, removed.Type);
        Assert.Equal(added.Target.UserId, removed.Target!.UserId);
    }

    [Fact]
    public void 加好友映射成FriendAdd且操作者在Actor侧()
    {
        var notice = Assert.IsType<IncomingNotice>(
            QqBotEventMapper.Map(Frame(QqBotFixtures.FriendAdd), Platform));

        Assert.Equal(NoticeType.FriendAdd, notice.Type);
        Assert.Equal("FRIEND_ADD", notice.RawType);
        Assert.NotNull(notice.Actor);
        Assert.Null(notice.Target);
        Assert.Equal(ChatType.Private, notice.Chat.Type);
    }

    [Fact]
    public void 没有对应枚举值的事件记Unknown但保留原始类型()
    {
        var notice = Assert.IsType<IncomingNotice>(
            QqBotEventMapper.Map(Frame(QqBotFixtures.GroupAddRobot), Platform));

        Assert.Equal(NoticeType.Unknown, notice.Type);
        Assert.Equal("GROUP_ADD_ROBOT", notice.RawType);
        Assert.Equal(ChatType.Group, notice.Chat.Type);
    }

    [Fact]
    public void 畸形帧不抛异常()
    {
        Assert.Null(QqBotEventMapper.Map(null, Platform));
        Assert.Null(QqBotEventMapper.Map(Frame("{}"), Platform));
        Assert.Null(QqBotEventMapper.Map(Frame("{\"op\":0}"), Platform));
        Assert.Null(QqBotEventMapper.Map(Frame("{\"op\":0,\"t\":\"GROUP_MESSAGE_CREATE\"}"), Platform));
        Assert.Null(QqBotEventMapper.Map(Frame("{\"op\":0,\"t\":\"GROUP_MESSAGE_CREATE\",\"d\":{}}"), Platform));
        Assert.Null(QqBotEventMapper.MapDispatch(null, null, Platform));
        Assert.Null(QqBotEventMapper.MapDispatch("READY", new JsonObject(), Platform));
    }

    [Fact]
    public void 场景扩展里能取出auth_token()
    {
        var frame = Assert.IsType<JsonObject>(Frame(QqBotFixtures.GroupText));
        var data = Assert.IsType<JsonObject>(frame["d"]);

        // 群侧 message_scene.ext 比私聊多一个 auth_token（实测）
        Assert.NotNull(QqBotEventMapper.ReadSceneExt(data, "auth_token"));
        Assert.Null(QqBotEventMapper.ReadSceneExt(data, "not_exists"));
    }
}
