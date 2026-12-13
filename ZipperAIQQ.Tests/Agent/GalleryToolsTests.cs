using System.Text.Json;
using Microsoft.Extensions.AI;
using Serilog;
using ZipperAIQQ.Agent.Gallery;
using ZipperAIQQ.Agent.Media;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// 图库工具两件（<c>gallery_list</c> / <c>gallery_save</c>）：可见性、门禁、图片来源、参数可选性。
/// </summary>
/// <remarks>
/// <para>
/// 用**真 PermissionGate**（默认配置）与真图库目录：这两样恰恰是最容易写错的地方
/// （「这个角色该不该看见」「图到底有没有落盘」），假掉之后测的就只剩假实现。
/// 唯一的假实现是 <see cref="IImageFetcher"/> —— 测试不该去打真实网络。
/// </para>
/// <para>
/// 「参数可选」和 <see cref="ToolOptionalParamsTests"/> 是同一类故障（可空参数没给默认值 →
/// MEAI 当必填 → 模型少传一个就抛），这里按图库这一对工具各自钉一遍。
/// </para>
/// </remarks>
public sealed class GalleryToolsTests : IDisposable
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private readonly string _workspaceRoot = Path.Combine(
        Path.GetTempPath(), $"zipper-gallery-tools-{Guid.NewGuid():N}");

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

    private ImageGallery Gallery() => new(_workspaceRoot, Logger);

    private WorkspacePathResolver Workspace() => new(_workspaceRoot);

    private string SessionDirectory => Path.Combine(_workspaceRoot, "qq", "p10001");

    // ─────────────────────────── 可见性 / 门禁 ───────────────────────────

    [Fact]
    public void Normal_role_sees_no_gallery_tools()
    {
        // list 要 ReadFile、save 要 WriteFile，两者默认都从白名单起 —— 普通成员一个都不该看见
        var tools = CreateTools(Role.Normal);

        Assert.Empty(tools);
    }

    [Fact]
    public void Whitelist_role_sees_both_tools()
    {
        var tools = CreateTools(Role.Whitelist);

        Assert.Equal(2, tools.Count);
        Assert.Contains(tools, t => t.Name == GalleryTools.ListToolName);
        Assert.Contains(tools, t => t.Name == GalleryTools.SaveToolName);
    }

    [Fact]
    public void Catalog_declares_file_capabilities_for_both_tools()
    {
        // 能力位复用文件读写，不新增枚举值
        Assert.Equal(ToolCapability.ReadFile, ToolCatalog.CapabilityOf(GalleryTools.ListToolName));
        Assert.Equal(ToolCapability.WriteFile, ToolCatalog.CapabilityOf(GalleryTools.SaveToolName));

        // 图库没有平台专属：三个平台都可见（它发的是本地图片文件，人人都有）
        Assert.True(ToolCatalog.IsAvailableOn(GalleryTools.ListToolName, "qq"));
        Assert.True(ToolCatalog.IsAvailableOn(GalleryTools.SaveToolName, "qqbot"));
        Assert.True(ToolCatalog.IsAvailableOn(GalleryTools.SaveToolName, "douyin"));
    }

    [Fact]
    public async Task List_is_denied_when_the_role_is_downgraded_between_build_and_run()
    {
        // 门禁不止在"给不给 schema"那一层：执行前还要再查一次（防角色判定被绕过）
        var tools = CreateTools(Role.Whitelist, gate: new RevokingGate());
        var list = Find(tools, GalleryTools.ListToolName);

        var result = await list.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.Contains("权限不足", result?.ToString() ?? string.Empty);
    }

    // ─────────────────────────── 参数可选性 ───────────────────────────

    [Fact]
    public void List_schema_does_not_require_keyword()
    {
        var list = Find(CreateTools(Role.Whitelist), GalleryTools.ListToolName);

        Assert.DoesNotContain("keyword", RequiredOf(list));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("source")]
    public void Save_schema_does_not_require_optional_params(string name)
    {
        var save = Find(CreateTools(Role.Whitelist), GalleryTools.SaveToolName);

        Assert.DoesNotContain(name, RequiredOf(save));
    }

    [Fact]
    public async Task Save_works_without_any_argument()
    {
        // 模型最常这么调：什么都不传，指望"存刚才那张图"
        var save = Find(CreateTools(Role.Whitelist), GalleryTools.SaveToolName);

        var result = await save.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.NotNull(result);
    }

    // ─────────────────────────── list ───────────────────────────

    [Fact]
    public async Task List_on_empty_gallery_explains_how_to_put_images_in()
    {
        var list = Find(CreateTools(Role.Whitelist), GalleryTools.ListToolName);

        var result = await list.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);
        var text = result?.ToString() ?? string.Empty;

        Assert.Contains("图库是空的", text);
        // 空图库不能只说"没有"——得告诉模型下一步怎么存
        Assert.Contains("gallery_save", text);
    }

    [Fact]
    public async Task List_reports_count_and_sizes()
    {
        var gallery = Gallery();
        gallery.Save(new byte[2048], "image/png", "cat");
        gallery.Save([1], "image/webp", "dog");

        var list = Find(CreateTools(Role.Whitelist, gallery), GalleryTools.ListToolName);
        var text = (await list.InvokeAsync(new AIFunctionArguments(), CancellationToken.None))?.ToString() ?? "";

        Assert.Contains("图库共 2 张", text);
        Assert.Contains("cat.png（2.0 KB）", text);
        Assert.Contains("dog.webp", text);
    }

    [Fact]
    public async Task List_filters_by_keyword()
    {
        var gallery = Gallery();
        gallery.Save([1], "image/png", "cat");
        gallery.Save([1], "image/png", "dog");

        var list = Find(CreateTools(Role.Whitelist, gallery), GalleryTools.ListToolName);
        var text = (await list.InvokeAsync(
            new AIFunctionArguments { ["keyword"] = "cat" }, CancellationToken.None))?.ToString() ?? "";

        Assert.Contains("cat.png", text);
        Assert.DoesNotContain("dog.png", text);
    }

    // ─────────────────────────── save：入站图片 ───────────────────────────

    [Fact]
    public async Task Save_takes_the_latest_inbound_image_from_the_batch()
    {
        var fetcher = new FakeFetcher([9, 8, 7], "image/webp");
        var gallery = Gallery();

        var save = Find(
            CreateTools(Role.Whitelist, gallery, fetcher: fetcher, batch: BatchOf(
                "https://example.com/older.png",
                "https://example.com/latest.png")),
            GalleryTools.SaveToolName);

        var text = (await save.InvokeAsync(new AIFunctionArguments(), CancellationToken.None))?.ToString() ?? "";

        // 倒序取最近一张
        Assert.Equal("https://example.com/latest.png", fetcher.LastUrl);
        Assert.Contains("已存入图库", text);
        Assert.Contains("[图:", text);

        var item = Assert.Single(gallery.List());
        Assert.Equal([9, 8, 7], item.Bytes);
        Assert.EndsWith(".webp", item.Name);
    }

    [Fact]
    public async Task Save_uses_the_http_file_id_when_url_is_missing()
    {
        var fetcher = new FakeFetcher([1], "image/png");
        var chat = TestData.PrivateChat();
        var context = new ToolCallContext
        {
            Chat = chat,
            Sender = TestData.Sender(),
            Role = Role.Whitelist,
            Batch =
            [
                new IncomingMessage
                {
                    Chat = chat,
                    OccurredAt = DateTimeOffset.UtcNow,
                    Sender = TestData.Sender(),
                    Segments = [new ImageSegment(null, "https://example.com/from-fileid.png")],
                },
            ],
        };

        var save = Find(Tools(context, Gallery(), fetcher), GalleryTools.SaveToolName);

        await save.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.Equal("https://example.com/from-fileid.png", fetcher.LastUrl);
    }

    [Fact]
    public async Task Save_without_any_image_returns_a_readable_reason()
    {
        var save = Find(
            CreateTools(Role.Whitelist, fetcher: new FakeFetcher([1])),
            GalleryTools.SaveToolName);

        var text = (await save.InvokeAsync(new AIFunctionArguments(), CancellationToken.None))?.ToString() ?? "";

        Assert.Contains("没有图片", text);
        Assert.Contains("source", text);
    }

    [Fact]
    public async Task Save_from_an_http_source_downloads_it()
    {
        var fetcher = new FakeFetcher([4, 4], "image/gif");
        var gallery = Gallery();
        var save = Find(CreateTools(Role.Whitelist, gallery, fetcher: fetcher), GalleryTools.SaveToolName);

        var text = (await save.InvokeAsync(
            new AIFunctionArguments { ["source"] = "https://example.com/a.gif", ["name"] = "gif猫" },
            CancellationToken.None))?.ToString() ?? "";

        Assert.Equal("https://example.com/a.gif", fetcher.LastUrl);
        Assert.Contains("gif猫.gif", text);
        Assert.Single(gallery.List());
    }

    [Fact]
    public async Task Save_without_a_fetcher_explains_the_alternative()
    {
        var save = Find(CreateTools(Role.Whitelist), GalleryTools.SaveToolName);

        var text = (await save.InvokeAsync(
            new AIFunctionArguments { ["source"] = "https://example.com/a.png" },
            CancellationToken.None))?.ToString() ?? "";

        Assert.Contains("下载通道", text);
        Assert.Contains("相对路径", text);
    }

    // ─────────────────────────── save：工作区文件 ───────────────────────────

    [Fact]
    public async Task Save_from_a_workspace_relative_path()
    {
        Directory.CreateDirectory(SessionDirectory);
        File.WriteAllBytes(Path.Combine(SessionDirectory, "shot.webp"), [5, 5, 5, 5]);

        var gallery = Gallery();
        var save = Find(CreateTools(Role.Whitelist, gallery), GalleryTools.SaveToolName);

        var text = (await save.InvokeAsync(
            new AIFunctionArguments { ["source"] = "shot.webp" }, CancellationToken.None))?.ToString() ?? "";

        Assert.Contains("已存入图库", text);
        var item = Assert.Single(gallery.List());
        Assert.Equal("shot.webp", item.Name);
        Assert.Equal(4, item.SizeBytes);
    }

    [Fact]
    public async Task Save_rejects_a_path_outside_the_session_workspace()
    {
        var gallery = Gallery();
        var save = Find(CreateTools(Role.Whitelist, gallery), GalleryTools.SaveToolName);

        var text = (await save.InvokeAsync(
            new AIFunctionArguments { ["source"] = "../../etc/passwd" }, CancellationToken.None))?.ToString() ?? "";

        Assert.Contains("拒绝", text);
        Assert.Empty(gallery.List());
    }

    [Fact]
    public async Task Save_reports_a_missing_workspace_file()
    {
        var save = Find(CreateTools(Role.Whitelist), GalleryTools.SaveToolName);

        var text = (await save.InvokeAsync(
            new AIFunctionArguments { ["source"] = "nope.png" }, CancellationToken.None))?.ToString() ?? "";

        Assert.Contains("工作区里没有这个文件", text);
    }

    // ─────────────────────────── 辅助 ───────────────────────────

    private static AIFunction Find(IReadOnlyList<AITool> tools, string name) =>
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

    private IReadOnlyList<IncomingMessage> BatchOf(params string[] imageUrls)
    {
        var chat = TestData.PrivateChat();

        return imageUrls
            .Select((url, index) => new IncomingMessage
            {
                Chat = chat,
                OccurredAt = DateTimeOffset.UtcNow,
                EventId = $"e{index}",
                Sender = TestData.Sender(),
                Segments = [new TextSegment("看这张"), new ImageSegment(url, null)],
            })
            .ToList();
    }

    private IReadOnlyList<AITool> CreateTools(
        Role role,
        ImageGallery? gallery = null,
        IImageFetcher? fetcher = null,
        IReadOnlyList<IncomingMessage>? batch = null,
        IPermissionGate? gate = null)
    {
        var chat = TestData.PrivateChat();
        var context = new ToolCallContext
        {
            Chat = chat,
            Sender = TestData.Sender(),
            Role = role,
            Batch = batch ?? [],
        };

        return GalleryTools.Create(
            context, gate ?? new PermissionGate(), gallery ?? Gallery(), Workspace(), fetcher, Logger);
    }

    private IReadOnlyList<AITool> Tools(
        ToolCallContext context, ImageGallery gallery, IImageFetcher? fetcher) =>
        GalleryTools.Create(
            context,
            new PermissionGate(),
            gallery,
            Workspace(),
            fetcher,
            Logger);

    /// <summary>建工具时放行、执行时拒绝 —— 模拟"角色在两次判定之间被改小"。</summary>
    private sealed class RevokingGate : IPermissionGate
    {
        public PermissionDecision Check(ToolCapability capability, ToolCallContext context) =>
            PermissionDecision.Deny("权限不足：这个角色不能做这件事。");

        public bool IsAllowed(ToolCapability capability, Role role) => true;
    }

    /// <summary>固定返回同一张图的假下载器（测试不打真实网络）。</summary>
    private sealed class FakeFetcher(byte[] bytes, string mime = "image/png") : IImageFetcher
    {
        public string? LastUrl { get; private set; }

        public Task<FetchedImage?> FetchAsync(string url, string? fileId, CancellationToken ct = default)
        {
            LastUrl = url;
            return Task.FromResult<FetchedImage?>(new FetchedImage(bytes, mime));
        }
    }
}
