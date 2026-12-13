using Serilog;
using ZipperAIQQ.Core.Time;

namespace ZipperAIQQ.Agent.Gallery;

/// <summary>
/// 图库里的一张图。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Bytes"/> 是**按需读取**的：列图库（<c>gallery_list</c>）只需要名字和大小，
/// 一百张图一次性读进内存纯属浪费 —— 真要发图时给的是 <see cref="Path"/>，
/// 由通道自己去读文件。
/// </para>
/// </remarks>
public sealed class GalleryItem
{
    private byte[]? _bytes;

    internal GalleryItem(string name, string path, long sizeBytes)
    {
        Name = name;
        Path = path;
        SizeBytes = sizeBytes;
    }

    /// <summary>文件名（含扩展名）。这就是模型写 <c>[图:名字]</c> 时要填的东西。</summary>
    public string Name { get; }

    /// <summary>绝对路径（发图时交给 <c>ImageSegment</c>）。</summary>
    public string Path { get; }

    /// <summary>文件大小（字节）。</summary>
    public long SizeBytes { get; }

    /// <summary>图片字节（首次访问时读盘）。</summary>
    public byte[] Bytes => _bytes ??= File.ReadAllBytes(Path);
}

/// <summary>存图结果。</summary>
/// <param name="Name">最终文件名（已按重名规则加过 <c>-2</c> / <c>-3</c>）。</param>
/// <param name="Bytes">写入的字节数。</param>
public sealed record GallerySaveResult(string Name, int Bytes);

/// <summary>
/// 图库：工作区下的一堆图片文件，AI 能列、能发、能把入站图片存进来。
/// </summary>
/// <remarks>
/// <para>
/// **这是「表情」那条路的替代品**：QQ 官方机器人既发不好、也理解不了 QQ 系统表情表，
/// 所以不再维护「表情名 → face id」的映射，改成「名字 → 图片文件」。
/// </para>
/// <para>
/// 目录固定在工作区根的 <c>gallery/</c>（<c>{paths.workspace}/gallery</c>）：
/// 放在工作区里是因为它已经是部署侧唯一声明的可写目录（已在 <c>.gitignore</c> 里）。
/// </para>
/// <para>
/// **只认图片扩展名**：不认的（<c>.exe</c> / <c>.txt</c>）既列不出来也解析不到 ——
/// 否则模型一句 <c>[图:run.exe]</c> 就能把任意文件塞进发送链路。
/// </para>
/// </remarks>
public sealed class ImageGallery
{
    /// <summary>认的图片扩展名（比较不区分大小写）。</summary>
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    /// <summary>MIME → 扩展名（拿不到 MIME 时一律 <c>.png</c>）。</summary>
    private static readonly Dictionary<string, string> MimeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png",
        ["image/apng"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/jpg"] = ".jpg",
        ["image/pjpeg"] = ".jpg",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp",
        ["image/bmp"] = ".bmp",
        ["image/x-ms-bmp"] = ".bmp",
    };

    /// <summary>扩展名 → MIME（存本地文件时用；反查不到就交给 <c>Save</c> 的默认值）。</summary>
    private static readonly Dictionary<string, string> ExtensionMimes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
    };

    private readonly string _directory;
    private readonly ILogger _logger;
    private readonly Func<DateTimeOffset> _now;

    /// <summary>按工作区根目录建图库（<c>{workspaceRoot}/gallery</c>）。</summary>
    public ImageGallery(string workspaceRoot, ILogger logger)
        : this(workspaceRoot, logger, () => BeijingTime.Now)
    {
    }

    /// <summary>
    /// 注入「当前时间」的版本：自动命名要可断言，单测不该依赖真实时钟。
    /// </summary>
    public ImageGallery(string workspaceRoot, ILogger logger, Func<DateTimeOffset> now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(now);

        _directory = Path.Combine(Path.GetFullPath(workspaceRoot), "gallery");
        _logger = logger;
        _now = now;

        EnsureCreated();
    }

    /// <summary>图库目录（绝对路径）。</summary>
    public string DirectoryPath => _directory;

    /// <summary>
    /// 确保图库目录存在。
    /// </summary>
    /// <remarks>
    /// 建不出来（只读盘 / 权限不足）**不抛**：图库是附加能力，
    /// 让它把整个 Agent 池构建搞崩，等于「家里放不下照片就拆房子」。
    /// 此时 <see cref="List"/> 返回空、<see cref="Save"/> 失败并说明原因。
    /// </remarks>
    public void EnsureCreated()
    {
        try
        {
            Directory.CreateDirectory(_directory);
        }
        catch (IOException ex)
        {
            _logger.Warning(ex, "图库目录无法创建：{Directory}", _directory);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning(ex, "图库目录没有写权限：{Directory}", _directory);
        }
    }

    /// <summary>
    /// 列出图库里的图，可选按名字（不区分大小写）**包含**过滤。
    /// </summary>
    /// <param name="keyword">关键词；空 = 全列。</param>
    /// <param name="limit">最多返回多少张（默认 100）。</param>
    public IReadOnlyList<GalleryItem> List(string? keyword = null, int limit = 100)
    {
        var cap = Math.Max(1, limit);
        var key = keyword?.Trim();

        var items = new List<GalleryItem>();
        foreach (var file in EnumerateImages())
        {
            var name = Path.GetFileName(file);
            if (key is { Length: > 0 } && !name.Contains(key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long size;
            try
            {
                size = new FileInfo(file).Length;
            }
            catch (IOException)
            {
                // 刚好被删：跳过，不要让一次列目录失败
                continue;
            }

            items.Add(new GalleryItem(name, file, size));
        }

        return items
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Take(cap)
            .ToList();
    }

    /// <summary>
    /// 把名字解析成图库里的**绝对路径**；找不到或不合法返回 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 名字可以带扩展名（<c>猫猫头.png</c>），也可以不带（<c>猫猫头</c>，模型通常这么写）。
    /// 不带扩展名时按「去掉扩展名后相等」匹配；匹配到多张（<c>cat.png</c> 与 <c>cat.webp</c>）
    /// 就返回 <c>null</c> —— 让模型带扩展名说清楚，比替它猜一张更安全。
    /// </para>
    /// <para>
    /// **防穿越三道**：① 入参必须等于 <see cref="Path.GetFileName(string)"/> 的结果
    /// （<c>../</c>、子目录、绝对路径、<c>C:\x.png</c> 全部在此被拒）；
    /// ② 结果只可能来自 <see cref="EnumerateImages"/>（即图库目录的真实内容）；
    /// ③ 返回前再用 <see cref="IsUnder"/> 复核一次，符号链接指着外面也过不去。
    /// </para>
    /// </remarks>
    public string? Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var trimmed = name.Trim();

        if (trimmed.Contains('\0', StringComparison.Ordinal) ||
            trimmed is "." or ".." ||
            !string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
        {
            _logger.Debug("图库拒收非文件名：{Name}", trimmed);
            return null;
        }

        var candidates = EnumerateImages();

        var exact = candidates.FirstOrDefault(
            p => string.Equals(Path.GetFileName(p), trimmed, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return IsUnder(exact, _directory) ? exact : null;
        }

        // 给了扩展名但文件不存在 → 不再猜（拼错扩展名的意图不明确）
        if (Path.HasExtension(trimmed))
        {
            return null;
        }

        var byBaseName = candidates
            .Where(p => string.Equals(
                Path.GetFileNameWithoutExtension(p), trimmed, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (byBaseName.Count != 1)
        {
            if (byBaseName.Count > 1)
            {
                _logger.Debug("图库里有多张同名（不同扩展名）的图：{Name}", trimmed);
            }

            return null;
        }

        return IsUnder(byBaseName[0], _directory) ? byBaseName[0] : null;
    }

    /// <summary>
    /// 把字节存进图库，返回最终文件名与字节数。
    /// </summary>
    /// <param name="bytes">图片字节。</param>
    /// <param name="mime">图片的 MIME（用来推扩展名；认不出一律 <c>.png</c>）。</param>
    /// <param name="name">想要的名字；空 = 自动命名 <c>img-{yyyyMMdd-HHmmss}</c>。</param>
    /// <remarks>重名不覆盖：自动加 <c>-2</c>、<c>-3</c>…… 并存，历史消息里的 <c>[图:旧名字]</c> 才不会指向另一张图。</remarks>
    public GallerySaveResult Save(byte[] bytes, string? mime, string? name)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        EnsureCreated();

        var extension = ExtensionForMime(mime);
        var baseName = BaseNameOf(name);

        if (baseName is null)
        {
            var stamp = _now().ToString("yyyyMMdd-HHmmss");
            baseName = "img-" + stamp + extension;
        }
        else if (!HasAllowedExtension(baseName))
        {
            baseName += extension;
        }

        var stem = Path.GetFileNameWithoutExtension(baseName);
        var suffix = Path.GetExtension(baseName);

        for (var index = 1; index < 1000; index++)
        {
            var candidate = index == 1 ? stem + suffix : $"{stem}-{index}{suffix}";
            var path = Path.Combine(_directory, candidate);

            if (!IsUnder(path, _directory))
            {
                // 理论上走不到（名字已被压成文件名）；留着是因为"拼路径"这件事本身就是风险点
                throw new InvalidOperationException($"图库路径越界：{candidate}");
            }

            try
            {
                // CreateNew：并发两次同名保存时也不会互相覆盖（先创建成功的那次赢）
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(bytes);
                stream.Flush();

                _logger.Information("图库存入 {Name}（{Bytes} 字节）", candidate, bytes.Length);
                return new GallerySaveResult(candidate, bytes.Length);
            }
            catch (IOException) when (File.Exists(path))
            {
                // 重名 → 换下一个后缀
            }
        }

        throw new IOException($"图库里同名文件已经太多，放弃保存：{baseName}");
    }

    /// <summary>
    /// 把磁盘上的一张图存进图库（<c>gallery_save</c> 的工作区文件路径那条路）。
    /// </summary>
    /// <param name="absoluteSourcePath">源文件的绝对路径。</param>
    /// <param name="name">想要的名字；空 = 自动命名。</param>
    /// <returns>成功为 <c>true</c>；源文件不存在 / 读不出来 / 写不进去为 <c>false</c>。</returns>
    public bool TrySaveFromFile(string absoluteSourcePath, string? name)
    {
        if (string.IsNullOrWhiteSpace(absoluteSourcePath))
        {
            return false;
        }

        try
        {
            if (!File.Exists(absoluteSourcePath))
            {
                return false;
            }

            var bytes = File.ReadAllBytes(absoluteSourcePath);
            var mime = ExtensionMimes.GetValueOrDefault(Path.GetExtension(absoluteSourcePath));

            Save(bytes, mime, name);
            return true;
        }
        catch (IOException ex)
        {
            _logger.Warning(ex, "从文件存图库失败：{Path}", absoluteSourcePath);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning(ex, "从文件存图库没有权限：{Path}", absoluteSourcePath);
            return false;
        }
    }

    /// <summary>该扩展名是不是图库认的图片类型。</summary>
    public static bool HasAllowedExtension(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        AllowedExtensions.Contains(Path.GetExtension(fileName));

    /// <summary>MIME → 扩展名；认不出（或没给）一律 <c>.png</c>。</summary>
    public static string ExtensionForMime(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime))
        {
            return ".png";
        }

        // "image/webp; charset=binary" 这种带参数的要先切掉
        var bare = mime.Split(';')[0].Trim();
        return MimeExtensions.GetValueOrDefault(bare) ?? ".png";
    }

    /// <summary>扩展名 → MIME（认不出返回 <c>null</c>，由 <see cref="Save"/> 兜 <c>.png</c>）。</summary>
    public static string? MimeForExtension(string? extension) =>
        string.IsNullOrWhiteSpace(extension)
            ? null
            : ExtensionMimes.GetValueOrDefault(extension);

    /// <summary>把模型给的名字压成安全文件名（去掉目录成分与非法字符，没有就返回 <c>null</c>）。</summary>
    private static string? BaseNameOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var fileName = Path.GetFileName(name.Trim());
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = fileName.Select(c => invalid.Contains(c) ? '-' : c).ToArray();
        var cleaned = new string(chars).Trim(' ', '.', '-');

        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>图库目录里的图片文件（绝对路径，按名字排序）。</summary>
    private List<string> EnumerateImages()
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                return [];
            }

            return Directory
                .EnumerateFiles(_directory)
                .Where(HasAllowedExtension)
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (IOException ex)
        {
            _logger.Warning(ex, "枚举图库失败：{Directory}", _directory);
            return [];
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning(ex, "枚举图库没有权限：{Directory}", _directory);
            return [];
        }
    }

    /// <summary>路径是否在根内（带分隔符比较，避免 <c>gallery</c> 命中 <c>gallery2</c>）。</summary>
    private static bool IsUnder(string path, string root)
    {
        var trimmedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var trimmedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        if (string.Equals(trimmedPath, trimmedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmedPath.StartsWith(
            trimmedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
