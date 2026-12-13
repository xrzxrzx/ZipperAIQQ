using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Gallery;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// 出站文本解析：<c>[图:名字]</c>（含旧别名 <c>[表情:名字]</c>）/ <c>[表情包:摘要|emoji=id]</c> / 纯文本。
/// </summary>
/// <remarks>
/// <para>
/// 这块曾经出过两个实测 bug：查不到的表情名会把 <c>[表情:摊手]</c> **字面量**发出去；
/// 表情包根本没有出站通道（用户发表情包 AI 复读不了）。第二条现在仍由 <c>[表情包:…]</c> 兜着。
/// </para>
/// <para>
/// 2026-12-13 起「表情表」换成「图库」：解析器不再认识 QQ face id，
/// 只认「名字 → 图库里的绝对路径」这个解析函数。所以这里用**真图库目录**造样本，
/// 而不是喂一份 JSON 表情表。
/// </para>
/// </remarks>
public sealed class MessageContentParserTests : IDisposable
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private readonly string _workspaceRoot = Path.Combine(
        Path.GetTempPath(), $"zipper-parser-{Guid.NewGuid():N}");

    private readonly ImageGallery _gallery;

    public MessageContentParserTests()
    {
        _gallery = new ImageGallery(_workspaceRoot, Logger);

        // 图库里的三张图：猫猫头（webp）/ 笑哭（png）/ 得意（jpg）
        _gallery.Save([1, 2, 3], "image/webp", "猫猫头");
        _gallery.Save([4, 5, 6], "image/png", "笑哭");
        _gallery.Save([7, 8, 9], "image/jpeg", "得意");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录删不掉不算失败
        }
    }

    private List<MessageSegment> Parse(string text) => MessageContentParser.Parse(text, _gallery.Resolve);

    // ─────────────────────────── 纯文本 ───────────────────────────

    [Fact]
    public void Plain_text_becomes_single_text_segment()
    {
        var text = Assert.Single(Parse("今天天气不错"));

        Assert.Equal("今天天气不错", Assert.IsType<TextSegment>(text).Text);
    }

    [Fact]
    public void Empty_text_yields_no_segments() => Assert.Empty(Parse(""));

    // ─────────────────────────── 图 ───────────────────────────

    [Fact]
    public void Explicit_image_marker_becomes_image_segment_with_gallery_path()
    {
        var segments = Parse("哈哈哈[图:猫猫头]");

        Assert.Equal(2, segments.Count);
        Assert.IsType<TextSegment>(segments[0]);

        var image = Assert.IsType<ImageSegment>(segments[1]);
        Assert.Null(image.Url);
        Assert.NotNull(image.FileId);
        Assert.True(Path.IsPathRooted(image.FileId));
        Assert.Equal("猫猫头.webp", Path.GetFileName(image.FileId));
    }

    [Fact]
    public void Name_with_extension_resolves_to_the_same_image()
    {
        var withExtension = Parse("[图:猫猫头.webp]");
        var withoutExtension = Parse("[图:猫猫头]");

        Assert.Equal(
            Assert.IsType<ImageSegment>(Assert.Single(withExtension)).FileId,
            Assert.IsType<ImageSegment>(Assert.Single(withoutExtension)).FileId);
    }

    [Fact]
    public void Bare_bracket_name_is_also_recognized()
    {
        // 模型经常直接写 [猫猫头]，这是"更自然"的写法，也必须认
        var segments = Parse("好耶[猫猫头]");

        Assert.Equal(2, segments.Count);
        Assert.Equal("猫猫头.webp", Path.GetFileName(Assert.IsType<ImageSegment>(segments[1]).FileId));
    }

    // ───────────────────── 旧别名 [表情:名字] ─────────────────────

    [Fact]
    public void Legacy_face_marker_is_treated_as_an_image_marker()
    {
        // 历史提示词 / 历史消息里还有 [表情:xxx]：不能让它变成废纸
        var legacy = Parse("[表情:笑哭]");
        var modern = Parse("[图:笑哭]");

        Assert.Equal(
            Assert.IsType<ImageSegment>(Assert.Single(modern)).FileId,
            Assert.IsType<ImageSegment>(Assert.Single(legacy)).FileId);
    }

    // ───────────────────── 查不到：不产段 ─────────────────────

    [Fact]
    public void Unknown_explicit_image_is_dropped_not_echoed()
    {
        var segments = MessageContentParser.Parse(
            "嗯[图:完全不存在的图]", _gallery.Resolve, out var skipReason);

        Assert.DoesNotContain(segments, s => s is TextSegment t && t.Text.Contains("图:"));
        Assert.Contains(segments, s => s is TextSegment t && t.Text == "嗯");

        // 原因要能传到上层（工具据此告诉模型"图库里没有这张图"）
        Assert.NotNull(skipReason);
        Assert.Contains("完全不存在的图", skipReason);
    }

    [Fact]
    public void Only_unknown_explicit_image_yields_no_segments()
    {
        // 整条消息只有一枚查不到的图标记：标记丢掉后什么都不剩。
        // 返回空列表 = "这条发不出去"，由上层把原因告诉模型 ——
        // 绝不能把 `[图:完全不存在]` 当话发出去（BUG-9 的翻版）。
        var segments = MessageContentParser.Parse(
            "[图:完全不存在]", _gallery.Resolve, out var skipReason);

        Assert.Empty(segments);
        Assert.NotNull(skipReason);
    }

    [Fact]
    public void Unknown_legacy_face_marker_is_dropped_too()
    {
        var segments = MessageContentParser.Parse(
            "[表情:叉腰]", _gallery.Resolve, out var skipReason);

        Assert.Empty(segments);
        Assert.NotNull(skipReason);
    }

    [Fact]
    public void Unknown_explicit_image_before_text_keeps_only_the_text()
    {
        var segments = Parse("[图:不存在]好呀");

        Assert.Equal("好呀", Assert.IsType<TextSegment>(Assert.Single(segments)).Text);
    }

    [Fact]
    public void Bare_bracket_that_is_not_an_image_is_kept_as_is()
    {
        // 裸方括号不是"想发图"的证据：整条只有 [不是图] 时也要原样保留，
        // 否则模型说的 [重要] / [1] 会被吞掉。
        var segments = Parse("[不是图]");

        Assert.Equal("[不是图]", Assert.IsType<TextSegment>(Assert.Single(segments)).Text);
    }

    [Fact]
    public void Whitespace_only_text_keeps_the_old_behavior()
    {
        // 老路径不能被新逻辑带偏：不是图标记的输入仍返回原文一个文本段
        // （上层靠它区分"没内容可发"与"有内容但发不出去"）。
        var segments = Parse("   ");

        Assert.Equal("   ", Assert.IsType<TextSegment>(Assert.Single(segments)).Text);
    }

    // ─────────────────────────── 表情包（不变）───────────────────────────

    [Fact]
    public void Mface_marker_with_emoji_id_becomes_mface_segment()
    {
        // 渲染给模型的形式：[表情包:笑哭|emoji=39]，模型原样复制就能发回同一张
        var segments = Parse("[表情包:笑哭|emoji=39]");

        var mface = Assert.Single(segments.OfType<MfaceSegment>());
        Assert.Equal("39", mface.EmojiId);
        Assert.Equal("笑哭", mface.Summary);
    }

    [Fact]
    public void Mface_marker_without_id_says_so_instead_of_silently_dropping()
    {
        // 没有 emoji id 就发不出去 —— 必须说清楚，不能静默吞掉，
        // 否则模型会以为自己发出去了
        var segments = Parse("[表情包:猫猫头]");

        Assert.Empty(segments.OfType<MfaceSegment>());
        Assert.Contains(segments, s => s is TextSegment t && t.Text.Contains("没有 id"));
    }

    // ─────────────────────────── 分段 ───────────────────────────

    [Fact]
    public void SplitByBlankLine_splits_on_double_newline()
    {
        var parts = MessageContentParser.SplitByBlankLine("第一句\n\n第二句\n\n第三句", maxCount: 10);

        Assert.Equal(3, parts.Count);
        Assert.Equal("第一句", parts[0]);
    }

    [Fact]
    public void SplitByBlankLine_respects_max_count()
    {
        var parts = MessageContentParser.SplitByBlankLine("一\n\n二\n\n三\n\n四", maxCount: 2);

        Assert.Equal(2, parts.Count);
    }

    [Fact]
    public void SplitByBlankLine_on_single_line_returns_one()
    {
        var parts = MessageContentParser.SplitByBlankLine("只有一句", maxCount: 5);

        Assert.Single(parts);
    }
}
