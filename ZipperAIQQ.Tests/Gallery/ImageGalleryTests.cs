using Serilog;
using ZipperAIQQ.Agent.Gallery;

namespace ZipperAIQQ.Tests.Gallery;

/// <summary>
/// 图库（<see cref="ImageGallery"/>）：目录约定、列目录、名字解析（防穿越）、存图（重名递增 / 扩展名推断）。
/// </summary>
/// <remarks>
/// 用真临时目录而不是内存 fake：图库的全部价值就在"文件真的落在哪、名字真的叫什么"，
/// 把这一层抽出接口去假掉，测的就只剩"我写对了假实现"。
/// 时钟注入是为了让自动命名可断言（<c>img-{yyyyMMdd-HHmmss}</c> 不该靠跑测试那一刻的真实时间）。
/// </remarks>
public sealed class ImageGalleryTests : IDisposable
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"zipper-gallery-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录删不掉不算失败
        }
    }

    private string GalleryDirectory => Path.Combine(Path.GetFullPath(_root), "gallery");

    private ImageGallery NewGallery(Func<DateTimeOffset>? now = null) =>
        now is null ? new ImageGallery(_root, Logger) : new ImageGallery(_root, Logger, now);

    /// <summary>2026-12-13 22:05:09（北京时）—— 自动命名的对照值。</summary>
    private static DateTimeOffset FixedNow() =>
        new(2026, 12, 13, 22, 5, 9, TimeSpan.FromHours(8));

    private void WriteImage(string name, byte[]? bytes = null)
    {
        Directory.CreateDirectory(GalleryDirectory);
        File.WriteAllBytes(Path.Combine(GalleryDirectory, name), bytes ?? [1, 2, 3]);
    }

    // ─────────────────────────── 目录 ───────────────────────────

    [Fact]
    public void Constructor_creates_the_gallery_directory_under_the_workspace_root()
    {
        var gallery = NewGallery();

        Assert.True(Directory.Exists(gallery.DirectoryPath));
        Assert.Equal(GalleryDirectory, gallery.DirectoryPath);
    }

    // ─────────────────────────── 列 ───────────────────────────

    [Fact]
    public void List_returns_only_images_sorted_by_name()
    {
        WriteImage("b.png");
        WriteImage("a.jpg");
        WriteImage("note.txt");     // 不认的扩展名不该出现
        WriteImage("cat.exe");

        var names = NewGallery().List().Select(i => i.Name).ToArray();

        Assert.Equal(["a.jpg", "b.png"], names);
    }

    [Fact]
    public void List_keyword_filters_case_insensitively()
    {
        WriteImage("Cat.png");
        WriteImage("dog.png");
        WriteImage("cat-dog.png");

        var names = NewGallery().List("CAT").Select(i => i.Name).ToArray();

        // 排序是 OrdinalIgnoreCase：'-'(0x2D) 排在 '.'(0x2E) 前面，所以 cat-dog 在前
        Assert.Equal(["cat-dog.png", "Cat.png"], names);
    }

    [Fact]
    public void List_keyword_without_match_returns_empty()
    {
        WriteImage("cat.png");

        Assert.Empty(NewGallery().List("zebra"));
    }

    [Fact]
    public void List_reports_size_and_absolute_path()
    {
        WriteImage("a.png", new byte[2048]);

        var item = Assert.Single(NewGallery().List());

        Assert.Equal("a.png", item.Name);
        Assert.Equal(2048, item.SizeBytes);
        Assert.Equal(2048, item.Bytes.Length);
        Assert.True(Path.IsPathRooted(item.Path));
        Assert.Equal(GalleryDirectory, Path.GetDirectoryName(item.Path));
    }

    [Fact]
    public void List_respects_limit()
    {
        WriteImage("a.png");
        WriteImage("b.png");
        WriteImage("c.png");

        Assert.Equal(2, NewGallery().List(null, limit: 2).Count);
    }

    [Fact]
    public void List_on_missing_directory_returns_empty_instead_of_throwing()
    {
        var gallery = NewGallery();
        Directory.Delete(gallery.DirectoryPath, recursive: true);

        Assert.Empty(gallery.List());
    }

    // ─────────────────────────── 解析（防穿越）───────────────────────────

    [Fact]
    public void Resolve_accepts_name_with_and_without_extension()
    {
        WriteImage("cat.png");
        var gallery = NewGallery();

        Assert.NotNull(gallery.Resolve("cat.png"));
        Assert.NotNull(gallery.Resolve("cat"));
        Assert.Equal(gallery.Resolve("cat.png"), gallery.Resolve("cat"));
    }

    [Fact]
    public void Resolve_is_case_insensitive()
    {
        WriteImage("Cat.PNG");

        Assert.NotNull(NewGallery().Resolve("cat"));
    }

    [Theory]
    [InlineData("../secret.png")]
    [InlineData("..")]
    [InlineData("sub/cat.png")]
    [InlineData(@"sub\cat.png")]
    [InlineData("/etc/passwd")]
    [InlineData(@"C:\Windows\win.ini")]
    public void Resolve_rejects_anything_that_is_not_a_bare_file_name(string name)
    {
        WriteImage("cat.png");

        Assert.Null(NewGallery().Resolve(name));
    }

    [Theory]
    [InlineData("nope.png")]
    [InlineData("note.txt")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Resolve_returns_null_for_unknown_or_non_image(string? name)
    {
        WriteImage("note.txt");

        Assert.Null(NewGallery().Resolve(name));
    }

    [Fact]
    public void Resolve_returns_null_when_the_base_name_matches_several_images()
    {
        // cat.png 与 cat.webp 同时存在：「cat」指向哪张都不对，让模型带扩展名说清楚
        WriteImage("cat.png");
        WriteImage("cat.webp");
        var gallery = NewGallery();

        Assert.Null(gallery.Resolve("cat"));
        Assert.NotNull(gallery.Resolve("cat.webp"));
    }

    // ─────────────────────────── 存 ───────────────────────────

    [Theory]
    [InlineData("image/webp", ".webp")]
    [InlineData("image/jpeg", ".jpg")]
    [InlineData("image/gif", ".gif")]
    [InlineData("image/png; charset=binary", ".png")]
    [InlineData("application/octet-stream", ".png")]
    [InlineData(null, ".png")]
    public void Save_infers_the_extension_from_mime(string? mime, string expectedExtension)
    {
        var result = NewGallery().Save([1, 2, 3], mime, "cat");

        Assert.Equal("cat" + expectedExtension, result.Name);
    }

    [Fact]
    public void Save_auto_names_with_the_injected_clock()
    {
        var result = NewGallery(FixedNow).Save([1], "image/png", null);

        Assert.Equal("img-20261213-220509.png", result.Name);
    }

    [Fact]
    public void Save_keeps_an_extension_already_present_in_the_name()
    {
        var result = NewGallery().Save([1], "image/png", "cat.jpeg");

        Assert.Equal("cat.jpeg", result.Name);
    }

    [Fact]
    public void Save_adds_a_suffix_instead_of_overwriting_on_collision()
    {
        var gallery = NewGallery();

        Assert.Equal("cat.png", gallery.Save([1], "image/png", "cat").Name);
        Assert.Equal("cat-2.png", gallery.Save([2], "image/png", "cat").Name);
        Assert.Equal("cat-3.png", gallery.Save([3], "image/png", "cat").Name);

        // 三张都在（不是覆盖）
        Assert.Equal(3, gallery.List().Count);
    }

    [Fact]
    public void Save_strips_directory_parts_from_the_requested_name()
    {
        var result = NewGallery().Save([1], "image/png", "../evil/cat.png");

        Assert.Equal("cat.png", result.Name);
        Assert.True(File.Exists(Path.Combine(GalleryDirectory, "cat.png")));
    }

    [Fact]
    public void Save_reports_the_written_byte_count()
    {
        var result = NewGallery().Save(new byte[1500], "image/png", "big");

        Assert.Equal(1500, result.Bytes);
    }

    [Fact]
    public void Saved_image_is_listed_and_resolvable()
    {
        var gallery = NewGallery();
        gallery.Save([1, 2, 3], "image/webp", "猫猫头");

        Assert.Equal("猫猫头.webp", Assert.Single(gallery.List()).Name);
        Assert.NotNull(gallery.Resolve("猫猫头"));
    }

    [Fact]
    public void TrySaveFromFile_copies_the_file_into_the_gallery()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source.webp");
        File.WriteAllBytes(source, [7, 7, 7]);

        var gallery = NewGallery();

        Assert.True(gallery.TrySaveFromFile(source, "fromfile"));

        var item = Assert.Single(gallery.List());
        Assert.Equal("fromfile.webp", item.Name);
        Assert.Equal([7, 7, 7], item.Bytes);
    }

    [Fact]
    public void TrySaveFromFile_returns_false_for_a_missing_source()
    {
        Assert.False(NewGallery().TrySaveFromFile(Path.Combine(_root, "nope.png"), "x"));
    }
}
