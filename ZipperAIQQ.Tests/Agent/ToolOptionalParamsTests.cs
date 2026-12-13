using System.Text.Json;
using Microsoft.Extensions.AI;
using Serilog;
using ZipperAIQQ.Agent.Gallery;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Messages;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// 工具的可选参数必须真的"可选"（BUG：<c>search_history</c> 不传 from/to 就抛异常）。
/// </summary>
/// <remarks>
/// <para>
/// 生产实证（2026-12-13 19:15，`logs/zipper-20261213.log`）：
/// <code>
/// [ERR] 工具 search_history 抛异常（0ms）参数=keyword=2.0.26-next, limit=10
/// System.ArgumentException: The arguments dictionary is missing a value for the required parameter 'from'.
/// </code>
/// </para>
/// <para>
/// 根因：lambda 参数写成 <c>string? from</c> 只是**可空注解**，运行时类型仍是 <c>string</c>，
/// 而 MEAI 的反射编组按 <c>ParameterInfo.HasDefaultValue</c> 判必填 —— 没有默认值 = 必填，
/// 模型只传 keyword/limit 时编组直接抛。必须写成 <c>string? from = null</c>（可空值类型同理）。
/// </para>
/// <para>
/// 判据分两层，缺一不可：
/// <list type="number">
///   <item>JSON Schema 的 <c>required</c> 里**不许**出现这些可选参数（模型是照 schema 填的）；</item>
///   <item>按模型那条失败调用**真跑一次**（只给必填参数），不许抛。</item>
/// </list>
/// 只看第 1 条不够 —— schema 对了、编组仍可能因为别的原因炸，所以第 2 条是硬的。
/// </para>
/// </remarks>
public sealed class ToolOptionalParamsTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private static readonly ChatRef Chat = new()
    {
        Platform = "qqbot",
        Type = ChatType.Private,
        Id = "5B07FB870B26AEB0BFF67D5B894AFAFE",
    };

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-toolopt-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;
    private readonly SqliteDatabase _db;
    private readonly SqliteMessageStore _store;

    public ToolOptionalParamsTests()
    {
        _connectionString = $"Data Source={_dbPath}";
        _db = new SqliteDatabase(_connectionString, Logger);
        _store = new SqliteMessageStore(_db);
    }

    public async Task InitializeAsync() =>
        await new DatabaseInitializer(_connectionString, Logger).InitializeAsync();

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
            // 连接池可能还持有句柄；临时文件删不掉不影响结论
        }
    }

    private static AIFunction Find(IEnumerable<AITool> tools, string name) =>
        tools.OfType<AIFunction>().Single(t => t.Name == name);

    /// <summary>把 JSON Schema 的 required 读出来（没有就是空集）。</summary>
    private static HashSet<string> RequiredOf(AIFunction function)
    {
        using var doc = JsonDocument.Parse(function.JsonSchema.GetRawText());
        if (!doc.RootElement.TryGetProperty("required", out var required) ||
            required.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return required.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private AIFunction BuildSearch() =>
        Find(MessageTools.Create(_store, Chat, maxResults: 10, allowCrossSession: true),
            MessageTools.SearchToolName);

    [Theory]
    [InlineData("from")]
    [InlineData("to")]
    public void Search_history_schema_does_not_require_optional_params(string name) =>
        Assert.DoesNotContain(name, RequiredOf(BuildSearch()));

    [Fact]
    public async Task Search_history_works_without_from_to()
    {
        // 这就是生产里炸掉的那次调用形状：只给 keyword + limit。
        // 修复前这里会抛 ArgumentException（missing a value for the required parameter 'from'）。
        var function = BuildSearch();

        var result = await function.InvokeAsync(new AIFunctionArguments
        {
            ["keyword"] = "2.0.26-next",
            ["limit"] = 10,
        });

        Assert.Contains("没搜到", result?.ToString() ?? string.Empty);
    }

    [Fact]
    public async Task Search_history_works_with_only_keyword()
    {
        // 连 limit 都不给：limit 是 int?，同样不能被当成必填。
        var function = BuildSearch();

        var result = await function.InvokeAsync(new AIFunctionArguments { ["keyword"] = "晚安" });

        Assert.NotNull(result);
        Assert.Contains("晚安", result!.ToString()!);
    }

    [Fact]
    public async Task Cross_session_search_works_without_platform()
    {
        var function = Find(
            MessageTools.Create(_store, Chat, maxResults: 10, allowCrossSession: true),
            MessageTools.CrossSessionSearchToolName);

        Assert.DoesNotContain("platform", RequiredOf(function));

        var result = await function.InvokeAsync(new AIFunctionArguments { ["keyword"] = "部署" });

        Assert.NotNull(result);
    }

    [Fact]
    public async Task Recent_history_works_without_count()
    {
        var function = Find(MessageTools.Create(_store, Chat, maxResults: 10), MessageTools.RecentToolName);

        Assert.DoesNotContain("count", RequiredOf(function));

        var result = await function.InvokeAsync(new AIFunctionArguments());

        Assert.NotNull(result);
    }

    [Fact]
    public async Task List_faces_successor_gallery_list_works_without_keyword()
    {
        // 表情表下线后接替它的是图库（gallery_list）：唯一的参数是可空的 keyword，
        // 模型想"看看有什么"时不会传参 —— 与当年 list_faces 同一个坑。
        var root = Path.Combine(Path.GetTempPath(), $"zipper-toolopt-gallery-{Guid.NewGuid():N}");
        try
        {
            var gallery = new ImageGallery(root, Logger);
            var function = GalleryTools.Create(
                    new ZipperAIQQ.Agent.Security.ToolCallContext
                    {
                        Chat = Chat,
                        Sender = new SenderInfo { UserId = "10001", Nickname = "测试用户" },
                        Role = ZipperAIQQ.Agent.Security.Role.Whitelist,
                    },
                    new ZipperAIQQ.Agent.Security.PermissionGate(),
                    gallery,
                    new ZipperAIQQ.Agent.Security.WorkspacePathResolver(root),
                    imageFetcher: null,
                    Logger)
                .OfType<AIFunction>()
                .Single(t => t.Name == GalleryTools.ListToolName);

            Assert.DoesNotContain("keyword", RequiredOf(function));

            var result = await function.InvokeAsync(new AIFunctionArguments());

            Assert.NotNull(result);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录删不掉不影响结论
            }
        }
    }
}
