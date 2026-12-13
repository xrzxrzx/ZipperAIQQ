using System.Text.Json.Nodes;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.QqBot;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 出站报文拼装：@ 标签 / markdown / 引用 / 被动回复。
/// </summary>
/// <remarks>
/// 这些断言都盯着"发错了不会报错、只会静默不生效"的那几种：
/// 纯文本里的 @ 标签、markdown 里非空的 content、拿消息 id 当引用锚点。
/// </remarks>
public sealed class QqBotMessageComposerTests
{
    [Fact]
    public void markdown里保留at标签()
    {
        var segments = new MessageSegment[]
        {
            new TextSegment("你好 "),
            new MentionSegment(QqBotFixtures.SelfMemberOpenId),
            new TextSegment(" 看一下"),
        };

        var markdown = QqBotMessageComposer.ComposeMarkdown(segments);

        Assert.Contains("<qqbot-at-user id=\"", markdown, StringComparison.Ordinal);
        Assert.Contains(QqBotFixtures.SelfMemberOpenId, markdown, StringComparison.Ordinal);
        Assert.Contains("/>", markdown, StringComparison.Ordinal);
        Assert.EndsWith("看一下", markdown, StringComparison.Ordinal);
        Assert.True(QqBotMessageComposer.HasMention(segments));
    }

    [Fact]
    public void 纯文本降级时剥掉at标签()
    {
        // 模型自己写的标签（markdown 语法）混在纯文本里：纯文本不解析，必须剥掉
        var segments = new MessageSegment[]
        {
            new TextSegment("<qqbot-at-user id=\"" + QqBotFixtures.SelfMemberOpenId + "\" /> 看这个"),
            new MentionSegment(QqBotFixtures.SelfMemberOpenId),
        };

        var plain = QqBotMessageComposer.ComposePlainText(segments);

        Assert.DoesNotContain("qqbot-at-user", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("<", plain, StringComparison.Ordinal);
        Assert.Equal("看这个", plain);
    }

    [Theory]
    [InlineData("<qqbot-at-user id=\"X\" />")]
    [InlineData("<qqbot-at-user id=\"X\"/>")]
    [InlineData("<QQBOT-AT-USER id=\"X\" />")]
    public void 两种空格写法的标签都能剥(string tag)
    {
        Assert.Equal("hi", QqBotMessageComposer.StripMentionTags($"hi {tag}"));
        Assert.True(QqBotMessageComposer.ContainsAtTag(tag));
    }

    [Fact]
    public void 纯文本不含标签时原样保留()
    {
        Assert.Equal("普通消息", QqBotMessageComposer.StripMentionTags("  普通消息  "));
        Assert.Equal(string.Empty, QqBotMessageComposer.StripMentionTags(null));
    }

    [Fact]
    public void markdown消息体的content必须为空()
    {
        var body = QqBotMessageComposer.MarkdownBody("**粗体**", null, 0);

        Assert.Equal(QqBotMessageComposer.MsgTypeMarkdown, (int)body["msg_type"]!);
        Assert.Equal(string.Empty, (string)body["content"]!);
        Assert.Equal("**粗体**", (string)body["markdown"]!["content"]!);
        Assert.Null(body["msg_id"]);
    }

    [Fact]
    public void 纯文本消息体带被动回复参数()
    {
        var body = QqBotMessageComposer.TextBody("hi", QqBotFixtures.GroupMessageId, 1);

        Assert.Equal(QqBotMessageComposer.MsgTypeText, (int)body["msg_type"]!);
        Assert.Equal("hi", (string)body["content"]!);
        Assert.Equal(QqBotFixtures.GroupMessageId, (string)body["msg_id"]!);
        Assert.Equal(1, (int)body["msg_seq"]!);
    }

    [Fact]
    public void 没有被动id时不带msg_id字段()
    {
        var body = QqBotMessageComposer.TextBody("hi", null, 0);

        Assert.Null(body["msg_id"]);
        Assert.Null(body["msg_seq"]);
    }

    [Fact]
    public void 引用用REFIDX挂上去()
    {
        var body = QqBotMessageComposer.TextBody("hi", null, 0);
        Assert.True(QqBotMessageComposer.TryAttachReference(body, QqBotFixtures.GroupMessageRefIdx));

        var reference = Assert.IsType<JsonObject>(body["message_reference"]);
        Assert.Equal(QqBotFixtures.GroupMessageRefIdx, (string)reference["message_id"]!);
    }

    [Fact]
    public void 引用锚点不是REFIDX时跳过引用而不是抛裸参数异常()
    {
        var body = QqBotMessageComposer.TextBody("hi", null, 0);

        // 传消息 id 会静默不显示引用；但拼装层**不抛裸 ArgumentException**
        // （它不在 Channel/Failures 家族里，SendFailureClassifier 只会判成 Unknown）
        Assert.False(QqBotMessageComposer.TryAttachReference(body, QqBotFixtures.GroupMessageId));

        // 挂不上就不挂：正文照发，不因为一个装饰性字段把整条消息废掉
        Assert.Null(body["message_reference"]);
        Assert.Equal("hi", (string)body["content"]!);
    }

    [Fact]
    public void 空锚点不挂引用也不算错()
    {
        var body = QqBotMessageComposer.TextBody("hi", null, 0);

        Assert.False(QqBotMessageComposer.TryAttachReference(body, null));
        Assert.False(QqBotMessageComposer.TryAttachReference(body, "   "));
        Assert.Null(body["message_reference"]);
    }

    [Fact]
    public void 富媒体消息体与上传体()
    {
        var body = QqBotMessageComposer.MediaBody("FILE_INFO", null, 0);
        Assert.Equal(QqBotMessageComposer.MsgTypeMedia, (int)body["msg_type"]!);
        Assert.Equal("FILE_INFO", (string)body["media"]!["file_info"]!);

        var upload = QqBotMessageComposer.UploadFileBody(QqBotMediaUploader.FileTypeImage, "https://x/y.png");
        Assert.Equal(1, (int)upload["file_type"]!);
        Assert.Equal("https://x/y.png", (string)upload["url"]!);
        Assert.False((bool)upload["srv_send_msg"]!);
    }
}
