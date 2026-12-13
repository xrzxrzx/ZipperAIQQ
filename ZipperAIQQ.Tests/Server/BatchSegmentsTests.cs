using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Orchestration;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// BUG-02：一批合并消息的段必须**合并整批**交给 Agent。
/// </summary>
/// <remarks>
/// 原实现只取 <c>batch[^1].Segments</c> —— 「先发图、再发一句话」连发合并后，
/// 图片段会在 <c>AgentRunRequest.Segments</c> 里消失，视觉模型永远看不到图。
/// 这几个用例就是把「媒体段不许被批合并吃掉」钉死。
/// </remarks>
public sealed class BatchSegmentsTests
{
    private static ChatRef Chat => new() { Platform = "douyin", Type = ChatType.Private, Id = "u1" };

    private static IncomingMessage Msg(ChatRef chat, params MessageSegment[] segments) => new()
    {
        Chat = chat,
        Sender = new SenderInfo { UserId = "u1", Nickname = "拉链" },
        Segments = segments,
        OccurredAt = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.FromHours(8)),
    };

    [Fact]
    public void Merge_ImageOnlyBatch_KeepsImageSegment()
    {
        // Arrange：一批只有一条图片消息
        var batch = new[] { Msg(Chat, new ImageSegment("https://p3.douyinpic.com/a.webp", null)) };

        // Act
        var merged = BatchSegments.Merge(batch);

        // Assert
        var image = Assert.Single(merged.OfType<ImageSegment>());
        Assert.Equal("https://p3.douyinpic.com/a.webp", image.Url);
    }

    [Fact]
    public void Merge_ImageThenTextBatch_StillContainsImageSegment()
    {
        // Arrange：连发合并的典型形状 —— 先图、后一句话；图片段只在第一条里
        var batch = new[]
        {
            Msg(Chat, new ImageSegment("https://p3.douyinpic.com/a.webp", null)),
            Msg(Chat, new TextSegment("看看这张图")),
        };

        // Act
        var merged = BatchSegments.Merge(batch);

        // Assert：图片必须在（修复前这里是 0 个 ImageSegment，正是本 bug）
        var image = Assert.Single(merged.OfType<ImageSegment>());
        Assert.Equal("https://p3.douyinpic.com/a.webp", image.Url);

        // 文本段只保留最后一条的，不重复搬运（批内文本由 Request.Batch 逐行渲染）
        var text = Assert.Single(merged.OfType<TextSegment>());
        Assert.Equal("看看这张图", text.Text);
        Assert.Equal(2, merged.Count);
    }

    [Fact]
    public void Merge_SingleMessage_EqualsThatMessageSegments()
    {
        // Arrange：单条消息必须与改动前的行为完全等价
        MessageSegment[] segments =
        [
            new TextSegment("前半句"),
            new ImageSegment("https://p3.douyinpic.com/b.webp", null),
            new FaceSegment("14"),
        ];
        var batch = new[] { Msg(Chat, segments) };

        // Act
        var merged = BatchSegments.Merge(batch);

        // Assert
        Assert.Equal(segments, merged.ToArray());
    }

    [Fact]
    public void Merge_EmptyBatch_ReturnsEmptyList()
    {
        // Act
        var merged = BatchSegments.Merge([]);

        // Assert
        Assert.Empty(merged);
    }

    [Fact]
    public void Merge_MediaInMiddleOfBatch_KeepsOrderForImages()
    {
        // Arrange：批内两条都带图 + 最后一条带文本 —— 图片按批内顺序排在最前，文本收尾
        var batch = new[]
        {
            Msg(Chat, new ImageSegment("https://p3.douyinpic.com/1.webp", null), new TextSegment("第一句")),
            Msg(Chat, new ImageSegment("https://p3.douyinpic.com/2.webp", null), new TextSegment("第二句")),
        };

        // Act
        var merged = BatchSegments.Merge(batch);

        // Assert
        var urls = merged.OfType<ImageSegment>().Select(i => i.Url).ToArray();
        Assert.Equal(
            new[] { "https://p3.douyinpic.com/1.webp", "https://p3.douyinpic.com/2.webp" },
            urls);
        Assert.Equal("第二句", Assert.Single(merged.OfType<TextSegment>()).Text);
    }

    [Fact]
    public void Merge_VoiceThenTextBatch_KeepsRecordSegment()
    {
        // 语音和图片同类：只活在自己那条消息里（BUG-03 的链路也依赖这一条）。
        // 丢了语音段，模型就只能看到渲染文本里的 [语音]，转写结果永远进不了这一轮。
        var voice = new RecordSegment(FileId: null, Url: "https://example.invalid/v.silk", Text: "晚安啦", Transcriber: "deepseek-asr");
        var batch = new[]
        {
            Msg(Chat, voice),
            Msg(Chat, new TextSegment("听到了吗")),
        };

        // Act
        var merged = BatchSegments.Merge(batch);

        // Assert
        var record = Assert.Single(merged.OfType<RecordSegment>());
        Assert.Equal("晚安啦", record.Text);
        Assert.Equal("听到了吗", Assert.Single(merged.OfType<TextSegment>()).Text);
    }
}
