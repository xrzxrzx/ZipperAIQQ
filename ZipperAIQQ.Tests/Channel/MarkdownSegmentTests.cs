using System.Text.Json;
using Serilog;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Messages;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// <see cref="MarkdownSegment"/> 的**存储格式契约**（G8 缺的那一半）。
/// </summary>
/// <remarks>
/// <para>
/// <c>$type</c> 是落库格式的一部分（见 <see cref="MessageSegment"/> 的 remarks），
/// 所以这里钉两件事：
/// </para>
/// <list type="number">
///   <item>新类型 <c>"markdown"</c> 能往返（写进去、读回来还是 markdown 段）；</item>
///   <item><b>旧片段类型完全不受影响</b> —— 既包括经由同一套映射的往返，
///         也包括"历史库里的老 JSON（没有 markdown 这个值）照常读得出来"。</item>
/// </list>
/// </remarks>
public sealed class MarkdownSegmentTests
{
    /// <summary>与 <c>SqliteMessageStore</c> 完全一致的序列化口径（Web 默认：camelCase）。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // ─────────────────────────── JSON 往返 ───────────────────────────

    [Fact]
    public void markdown段能往返且类型正确()
    {
        var original = new MessageSegment[] { new MarkdownSegment("**状态** · 模型 `deepseek`") };

        var json = JsonSerializer.Serialize<IReadOnlyList<MessageSegment>>(original, JsonOptions);

        // 判别式就是存储格式：值必须是 "markdown"（改名等于让历史数据读不出来）
        Assert.Contains("\"$type\":\"markdown\"", json, StringComparison.Ordinal);

        var back = JsonSerializer.Deserialize<List<MessageSegment>>(json, JsonOptions);

        var markdown = Assert.IsType<MarkdownSegment>(Assert.Single(back!));
        Assert.Equal("**状态** · 模型 `deepseek`", markdown.Text);
    }

    [Fact]
    public void markdown段与文本段混排时保序且各自还原()
    {
        var original = new MessageSegment[]
        {
            new TextSegment("先说一句 "),
            new MarkdownSegment("- 列表项一\n- 列表项二"),
            new MentionSegment("OPENID"),
        };

        var json = JsonSerializer.Serialize<IReadOnlyList<MessageSegment>>(original, JsonOptions);
        var back = JsonSerializer.Deserialize<List<MessageSegment>>(json, JsonOptions)!;

        Assert.Collection(
            back,
            s => Assert.Equal("先说一句 ", Assert.IsType<TextSegment>(s).Text),
            s => Assert.Equal("- 列表项一\n- 列表项二", Assert.IsType<MarkdownSegment>(s).Text),
            s => Assert.Equal("OPENID", Assert.IsType<MentionSegment>(s).UserId));
    }

    [Fact]
    public void 旧片段类型刷新类型映射后依然一一还原()
    {
        // 加一个派生类型最怕的是"顺手改了别人的判别式"：这里把所有旧类型都过一遍
        var original = new MessageSegment[]
        {
            new TextSegment("文本"),
            new ImageSegment("https://x/a.png", "FILE_ID"),
            new MentionSegment("U1"),
            new ReplySegment("MSG_ID"),
            new FaceSegment("13"),
            new RecordSegment("REC_FILE", "https://x/a.amr", "转写", "napcat"),
        };

        var json = JsonSerializer.Serialize<IReadOnlyList<MessageSegment>>(original, JsonOptions);
        var back = JsonSerializer.Deserialize<List<MessageSegment>>(json, JsonOptions)!;

        Assert.Equal(original.Length, back.Count);

        Assert.Equal("文本", Assert.IsType<TextSegment>(back[0]).Text);
        Assert.Equal("https://x/a.png", Assert.IsType<ImageSegment>(back[1]).Url);
        Assert.Equal("FILE_ID", Assert.IsType<ImageSegment>(back[1]).FileId);
        Assert.Equal("U1", Assert.IsType<MentionSegment>(back[2]).UserId);
        Assert.Equal("MSG_ID", Assert.IsType<ReplySegment>(back[3]).MessageId);
        Assert.Equal("13", Assert.IsType<FaceSegment>(back[4]).Id);

        var record = Assert.IsType<RecordSegment>(back[5]);
        Assert.Equal("转写", record.Text);
        Assert.Equal("napcat", record.Transcriber);

        // 旧判别式一个都没变（只多了一个 "markdown"）
        Assert.DoesNotContain("\"$type\":\"markdown\"", json, StringComparison.Ordinal);
        Assert.Contains("\"$type\":\"text\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void 历史库里的老JSON不认识markdown也能照常反序列化()
    {
        // 老数据里只有 text/mention，从来没有 markdown 这个值 —— 加性新增不会让它读不出来
        const string legacyJson = """
            [{"$type":"text","text":"旧消息"},{"$type":"mention","userId":"U1"}]
            """;

        var back = JsonSerializer.Deserialize<List<MessageSegment>>(legacyJson, JsonOptions)!;

        Assert.Equal("旧消息", Assert.IsType<TextSegment>(back[0]).Text);
        Assert.Equal("U1", Assert.IsType<MentionSegment>(back[1]).UserId);
    }

}

/// <summary>
/// 真库往返：<c>segments_json</c> 存的就是同一套多态 JSON，必须能存能读。
/// </summary>
/// <remarks>
/// 用**临时文件**库而不是 <c>:memory:</c>：<see cref="SqliteDatabase"/> 每次读写都开新连接，
/// 内存库的生命周期跟着连接走（与 <c>SqliteMessageStoreTests</c> 同一口径）。
/// </remarks>
public sealed class MarkdownSegmentStorageTests : IAsyncLifetime
{
    private readonly string _dbPath;
    private readonly SqliteDatabase _db;
    private readonly SqliteMessageStore _store;

    public MarkdownSegmentStorageTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-md-{Guid.NewGuid():N}.db");
        var logger = new LoggerConfiguration().CreateLogger();
        _db = new SqliteDatabase($"Data Source={_dbPath}", logger);
        _store = new SqliteMessageStore(_db);
    }

    public async Task InitializeAsync()
    {
        var initializer = new DatabaseInitializer(
            $"Data Source={_dbPath}", new LoggerConfiguration().CreateLogger());
        await initializer.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();

        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task markdown段落库再读回还是markdown段且旧段落不受影响()
    {
        var chat = new ChatRef { Platform = "qqbot", Type = ChatType.Private, Id = "1" };

        await _store.AppendAsync(new IncomingMessage
        {
            Chat = chat,
            Sender = new SenderInfo { UserId = "1", Nickname = "主人" },
            Segments =
            [
                new TextSegment("前一版 "),
                new MarkdownSegment("**状态**"),
            ],
            OccurredAt = DateTimeOffset.UtcNow,
        });

        await _store.AppendAsync(new IncomingMessage
        {
            Chat = chat,
            Sender = new SenderInfo { UserId = "1", Nickname = "主人" },
            Segments = [new TextSegment("老消息")],
            OccurredAt = DateTimeOffset.UtcNow.AddSeconds(1),
        });

        var rows = await _store.GetRecentAsync(chat.SessionId, 10);

        Assert.Equal(2, rows.Count);

        // 老的那条一个字段都没变
        var legacyRow = rows.Single(row => row.Message.Segments.Count == 1);
        Assert.Equal("老消息", Assert.IsType<TextSegment>(legacyRow.Message.Segments[0]).Text);

        // 新的那条能取回 markdown 段（判别式 "markdown" 真的落进了 segments_json）
        var mixed = rows.Single(row => row.Message.Segments.Count == 2).Message.Segments;
        Assert.Equal("前一版 ", Assert.IsType<TextSegment>(mixed[0]).Text);
        Assert.Equal("**状态**", Assert.IsType<MarkdownSegment>(mixed[1]).Text);
    }
}
