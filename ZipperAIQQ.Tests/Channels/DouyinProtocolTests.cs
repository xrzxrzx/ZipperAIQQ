using System.Text.Json;
using System.Text.Json.Nodes;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Channels;

namespace ZipperAIQQ.Tests.Channels;

/// <summary>
/// 抖音协议层：出站帧（图片段的两种来源）与入站语音段（BUG-03）。
/// </summary>
/// <remarks>
/// 服务器自己生成的图（<c>/status</c>、<c>/help</c>）没有 URL，字节放在
/// <see cref="ImageSegment.FileId"/> 的 <c>base64://</c> 前缀里（见 <c>CommandRouter.ReplyAsync</c>）。
/// 旧实现只看 URL → 直接降级成文字「[图片]」，用户只能看到一个方括号（2026-11-05 实测）。
/// </remarks>
public sealed class DouyinProtocolTests
{
    // ─────────────────────────── 入站语音（BUG-03） ───────────────────────────

    /// <summary>原生形状：<c>content.kind</c> 是 audio / record / voice 且带地址。</summary>
    [Theory]
    [InlineData("audio")]
    [InlineData("record")]
    [InlineData("voice")]
    public void Native_voice_with_url_becomes_record_segment(string kind)
    {
        var message = Inbound(new
        {
            type = "message.private",
            threadId = "10086",
            serverMessageId = "m-voice",
            content = new { kind, url = "https://v3-web.douyinvod.com/v.m4a" },
        });

        Assert.NotNull(message);
        var record = Assert.IsType<RecordSegment>(Assert.Single(message.Segments));
        Assert.Equal("https://v3-web.douyinvod.com/v.m4a", record.Url);
        // 转写不在协议层做（FR-1.5）：这里只把地址递上来
        Assert.Null(record.Text);
        Assert.Null(record.Transcriber);
        // 抖音没有 OneBot 那种 record.file：不许伪造
        Assert.Null(record.FileId);
        Assert.False(record.TranscriptionFailed);
    }

    [Fact]
    public void Native_voice_without_url_keeps_placeholder()
    {
        var message = Inbound(new
        {
            type = "message.private",
            threadId = "10086",
            content = new { kind = "audio" },
        });

        Assert.NotNull(message);
        Assert.Equal("[语音]", Assert.IsType<TextSegment>(Assert.Single(message.Segments)).Text);
    }

    [Fact]
    public void Translated_voice_segment_becomes_record_segment()
    {
        // sidecar 侧现在把语音地址翻成 `{type:"audio", url}`（与 image 段同一种走法）
        var message = Inbound(new
        {
            type = "message.private",
            threadId = "10086",
            serverMessageId = "m-voice",
            segments = new object[]
            {
                new { type = "audio", url = "https://v3-web.douyinvod.com/v.m4a" },
            },
        });

        Assert.NotNull(message);
        var record = Assert.IsType<RecordSegment>(Assert.Single(message.Segments));
        Assert.Equal("https://v3-web.douyinvod.com/v.m4a", record.Url);
        Assert.Null(record.Text);
    }

    [Fact]
    public void Translated_voice_segment_without_url_keeps_placeholder()
    {
        var message = Inbound(new
        {
            type = "message.private",
            threadId = "10086",
            segments = new object[] { new { type = "audio" } },
        });

        Assert.NotNull(message);
        Assert.Equal("[语音]", Assert.IsType<TextSegment>(Assert.Single(message.Segments)).Text);
    }

    private static IncomingMessage? Inbound(object data) =>
        DouyinProtocol.ParseInbound(JsonSerializer.SerializeToNode(data)!.AsObject(), "douyin");

    // ─────────────────────────── 评论通知（BUG-07） ───────────────────────────

    /// <summary>正常帧：两个 id 都要在，kind / 正文原样带出来（正文的标签在 sidecar 侧已剥）。</summary>
    [Fact]
    public void Comment_notice_keeps_ids_kind_and_text()
    {
        var notice = ParseCommentNotice(new
        {
            kind = "at",
            commentId = "7300000000000000001",
            itemId = "7400000000000000001",
            fromUid = "1234567890123456",
            fromNickname = "小红",
            text = "提到了你：@机器人 测试",
            noticeId = "7500000000000000001",
        });

        Assert.NotNull(notice);
        Assert.Equal("7300000000000000001", notice.CommentId);
        Assert.Equal("7400000000000000001", notice.ItemId);
        Assert.Equal("at", notice.Kind);
        Assert.Equal("提到了你：@机器人 测试", notice.Text);
        Assert.Equal("1234567890123456", notice.FromUid);
        Assert.Equal("小红", notice.FromNickname);
        Assert.Equal("7500000000000000001", notice.NoticeId);
    }

    [Fact]
    public void Comment_notice_without_kind_defaults_to_other()
    {
        // 不认识的 notice_type 在 sidecar 侧就是 "other"；帧里缺 kind 时同样按 other 留档
        var notice = ParseCommentNotice(new { commentId = "c-1", itemId = "i-1" });

        Assert.NotNull(notice);
        Assert.Equal("other", notice.Kind);
        // 正文允许为空：空评论确实存在（只有 @ 没有字）
        Assert.Equal(string.Empty, notice.Text);
    }

    /// <summary>缺任一 id 就是不可用：回不了那一条、也读不了那条作品。</summary>
    [Theory]
    [InlineData(null, "i-1")]
    [InlineData("c-1", null)]
    public void Comment_notice_without_ids_is_null(string? commentId, string? itemId)
    {
        var data = new JsonObject
        {
            ["kind"] = "at",
            ["text"] = "提到了你",
        };

        if (commentId is not null)
        {
            data["commentId"] = commentId;
        }

        if (itemId is not null)
        {
            data["itemId"] = itemId;
        }

        Assert.Null(DouyinProtocol.ParseCommentNotice(data));
    }

    [Fact]
    public void Comment_notice_malformed_data_is_null()
    {
        Assert.Null(DouyinProtocol.ParseCommentNotice(null));

        // 空白 id 等同于缺字段（`GetNonEmpty` 的口径）：不能拿一串空格当评论 id 去定位
        Assert.Null(DouyinProtocol.ParseCommentNotice(new JsonObject { ["commentId"] = "   ", ["itemId"] = "i-1" }));
    }

    private static DouyinCommentNotice? ParseCommentNotice(object data) =>
        DouyinProtocol.ParseCommentNotice(JsonSerializer.SerializeToNode(data)!.AsObject());

    private static JsonObject Outbound(params MessageSegment[] segments)
    {
        var json = DouyinProtocol.BuildOutbound("douyin:p123", segments, replyTo: null, requestId: "r1");
        // 帧形状：{ type: "outbound", data: { session, segments, requestId } }
        return JsonNode.Parse(json)!.AsObject()["data"]!.AsObject();
    }

    [Fact]
    public void Inline_base64_image_becomes_data_segment()
    {
        var frame = Outbound(new ImageSegment(null, "base64://QUJD"));

        var segment = frame["segments"]!.AsArray()[0]!.AsObject();
        Assert.Equal("image", segment["type"]!.GetValue<string>());
        Assert.Equal("QUJD", segment["data"]!.GetValue<string>());
        Assert.Null(segment["url"]);
    }

    [Fact]
    public void Url_image_keeps_the_url_form()
    {
        var frame = Outbound(new ImageSegment("https://example.com/a.png", null));

        var segment = frame["segments"]!.AsArray()[0]!.AsObject();
        Assert.Equal("image", segment["type"]!.GetValue<string>());
        Assert.Equal("https://example.com/a.png", segment["url"]!.GetValue<string>());
        Assert.Null(segment["data"]);
    }

    [Fact]
    public void Image_without_url_or_base64_degrades_to_text_placeholder()
    {
        var frame = Outbound(new ImageSegment(null, "file-1234"));

        var segment = frame["segments"]!.AsArray()[0]!.AsObject();
        Assert.Equal("text", segment["type"]!.GetValue<string>());
        Assert.Equal("[图片]", segment["text"]!.GetValue<string>());
    }

    [Fact]
    public void Local_file_image_is_inlined_as_data_segment()
    {
        // 表情目录里的 `file` 允许写本地路径（QQ 侧直接交给 NapCat）；
        // 抖音这边必须由服务端读字节内联 —— 否则 sidecar 拿不到文件（2026-11-22）。
        var path = Path.Combine(Path.GetTempPath(), $"zipper-img-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        try
        {
            var frame = Outbound(new ImageSegment(path, null));

            var segment = frame["segments"]!.AsArray()[0]!.AsObject();
            Assert.Equal("image", segment["type"]!.GetValue<string>());
            Assert.Equal(
                Convert.ToBase64String(File.ReadAllBytes(path)),
                segment["data"]!.GetValue<string>());
            Assert.Null(segment["url"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Local_file_image_via_file_id_is_inlined_too()
    {
        var path = Path.Combine(Path.GetTempPath(), $"zipper-img-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47]);
        try
        {
            var frame = Outbound(new ImageSegment(null, path));

            var segment = frame["segments"]!.AsArray()[0]!.AsObject();
            Assert.Equal("image", segment["type"]!.GetValue<string>());
            Assert.False(string.IsNullOrEmpty(segment["data"]!.GetValue<string>()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Text_then_image_keeps_order()
    {
        var frame = Outbound(new TextSegment("看图"), new ImageSegment(null, "base64://QUJD"));

        var segments = frame["segments"]!.AsArray();
        Assert.Equal(2, segments.Count);
        Assert.Equal("text", segments[0]!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal("image", segments[1]!.AsObject()["type"]!.GetValue<string>());
    }

    [Fact]
    public void Face_and_mface_segments_are_dropped_not_rendered_as_literal_text()
    {
        // BUG-4：抖音底座（sidecar 的 CAPABILITIES 只有 text / image）没有发表情的实现。
        // 这两类段落以前落到 default 分支，被拼成「[表情]」「[表情包]」**当文字发出去**，
        // 用户看到的就是一串方括号。现在必须直接跳过。
        var frame = Outbound(
            new FaceSegment("4"),
            new MfaceSegment("39", null, "笑哭"),
            new TextSegment("好呀"));

        var segments = frame["segments"]!.AsArray();

        Assert.DoesNotContain(
            segments,
            s => s!.AsObject()["text"] is JsonNode text
                 && (text.GetValue<string>() == "[表情]" || text.GetValue<string>() == "[表情包]"));

        // 只剩文本那一段 —— 表情段不占位、也不留空壳
        var only = Assert.Single(segments);
        Assert.Equal("text", only!.AsObject()["type"]!.GetValue<string>());
        Assert.Equal("好呀", only.AsObject()["text"]!.GetValue<string>());
    }
}
