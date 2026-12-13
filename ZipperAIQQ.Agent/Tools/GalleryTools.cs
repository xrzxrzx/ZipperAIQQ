using Microsoft.Extensions.AI;
using Serilog;
using ZipperAIQQ.Agent.Gallery;
using ZipperAIQQ.Agent.Media;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Agent.Tools;

/// <summary>
/// 图库工具两件：<c>gallery_list</c>（看图库有什么）、<c>gallery_save</c>（把图存进图库）。
/// </summary>
/// <remarks>
/// <para>
/// 这是「QQ 系统表情表」的替代：不再有 <c>list_faces</c> + <c>[表情:名字]</c>，
/// 改成 <c>gallery_list</c> + <c>[图:名字]</c>（解析在 <see cref="MessageContentParser"/>）。
/// </para>
/// <para>
/// **能力位复用文件读写**，不新增枚举值：看图库 = <see cref="ToolCapability.ReadFile"/>，
/// 存图库 = <see cref="ToolCapability.WriteFile"/> —— 两件事本来就分别是"读文件"和"写文件"，
/// 再造两个位只会让权限页多两行、默认档位多两处要维护。
/// 两个工具**分开判**也是必要的：合成一个就等于「看得见图库的人也能往图库里塞图」。
/// </para>
/// <para>
/// 失败一律**返回说明**而不是抛异常（FR-6.4）：模型要知道"为什么不行"才能换条路
/// （先让对方发一张、或用工作区路径）。
/// </para>
/// </remarks>
public static class GalleryTools
{
    public const string ListToolName = "gallery_list";
    public const string SaveToolName = "gallery_save";

    /// <summary>列图库时最多回多少张（多了吃上下文，模型也用不完）。</summary>
    private const int MaxListed = 100;

    public static IReadOnlyList<AITool> Create(
        ToolCallContext context,
        IPermissionGate gate,
        ImageGallery gallery,
        WorkspacePathResolver workspace,
        IImageFetcher? imageFetcher,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(gallery);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(logger);

        // 两道闸（与文件工具同口径）：不可用的工具**连 schema 都不给**，
        // 给了它也只会让它反复撞墙；能用的时候执行前还会再过一次门禁。
        var tools = new List<AITool>(2);

        if (gate.IsAllowed(ToolCapability.ReadFile, context.Role))
        {
            tools.Add(CreateList(context, gate, gallery));
        }

        if (gate.IsAllowed(ToolCapability.WriteFile, context.Role))
        {
            tools.Add(CreateSave(context, gate, gallery, workspace, imageFetcher, logger));
        }

        return tools;
    }

    // ───────────── 看 ─────────────

    private static AIFunction CreateList(ToolCallContext context, IPermissionGate gate, ImageGallery gallery)
    {
        var function = AIFunctionFactory.Create(
            (string? keyword = null) =>
            {
                if (Deny(gate, ToolCapability.ReadFile, context) is { } denied)
                {
                    return denied;
                }

                var items = gallery.List(keyword, MaxListed);

                if (items.Count == 0)
                {
                    return string.IsNullOrWhiteSpace(keyword)
                        ? "图库是空的：现在没有任何图可以发。"
                          + "想往里面放图：调 gallery_save（不传 source 就存这条消息里最近的那张图，"
                          + "也可以给 http 链接或工作区里的相对路径）。"
                        : $"图库里没有名字含「{keyword}」的图。可以不带关键词再列一次，看看到底有什么。";
                }

                var lines = items.Select(i => $"- {i.Name}（{FormatSize(i.SizeBytes)}）");
                var header = string.IsNullOrWhiteSpace(keyword)
                    ? $"图库共 {items.Count} 张："
                    : $"名字含「{keyword}」的图共 {items.Count} 张：";

                return header + Environment.NewLine
                    + string.Join(Environment.NewLine, lines) + Environment.NewLine
                    + "发图：把 [图:名字] 写进 send_message 的消息里（名字照上面写，带不带扩展名都行）。";
            },
            name: ListToolName,
            description:
                "列出图库里的图片 —— 这就是你能发的**全部**图片。不传 keyword 列全部；" +
                "传 keyword 按文件名包含筛选。发图时把 [图:名字] 写进 send_message 的消息里。");

        return function;
    }

    // ───────────── 存 ─────────────

    private static AIFunction CreateSave(
        ToolCallContext context,
        IPermissionGate gate,
        ImageGallery gallery,
        WorkspacePathResolver workspace,
        IImageFetcher? imageFetcher,
        ILogger logger)
    {
        var function = AIFunctionFactory.Create(
            async (string? name = null, string? source = null, CancellationToken ct = default) =>
            {
                if (Deny(gate, ToolCapability.WriteFile, context) is { } denied)
                {
                    return denied;
                }

                var trimmed = source?.Trim();

                // ① 给了 http(s) 链接：下载后存
                if (!string.IsNullOrEmpty(trimmed) && IsHttpUrl(trimmed))
                {
                    return await SaveFromUrlAsync(trimmed, name, gallery, imageFetcher, logger, ct)
                        .ConfigureAwait(false);
                }

                // ② 给了别的东西：当成**工作区相对路径**
                if (!string.IsNullOrEmpty(trimmed))
                {
                    return await SaveFromWorkspaceAsync(
                            trimmed, name, gallery, workspace, context, logger, ct)
                        .ConfigureAwait(false);
                }

                // ③ 什么都没给：从本轮消息里倒序找最近的一张图
                var image = LatestInboundImage(context);
                if (image is null)
                {
                    return "这条消息里没有图片，也没给 source。想存图可以：让对方再发一张；" +
                           "或者用 source 给一个工作区里的相对路径 / http(s) 图片链接。";
                }

                if (HttpUrlOf(image) is { } url)
                {
                    return await SaveFromUrlAsync(url, name, gallery, imageFetcher, logger, ct)
                        .ConfigureAwait(false);
                }

                if (LocalPathOf(image) is { } localPath)
                {
                    return SaveFromLocalFile(localPath, name, gallery, logger);
                }

                return "这条消息里的图片没有可下载的链接（平台只给了内部文件标识），存不进图库。" +
                       "可以让对方直接发图片，或先用 file_* 把图放到工作区再传相对路径。";
            },
            name: SaveToolName,
            description:
                "把一张图片存进图库，之后就能用 [图:名字] 发出去。" +
                "source 不传 = 存这条消息里最近的那张图；source 是 http(s) 链接 = 下载后存；" +
                "source 是本会话工作区里的相对路径 = 把那个文件存进图库。" +
                "name 不传就用源文件的名字（从链接 / 消息里存时自动命名），重名不会覆盖旧的。");

        return function;
    }

    // ───────────── 加载实现 ─────────────

    private static async Task<string> SaveFromUrlAsync(
        string url,
        string? name,
        ImageGallery gallery,
        IImageFetcher? imageFetcher,
        ILogger logger,
        CancellationToken ct)
    {
        if (imageFetcher is null)
        {
            return "当前没有可用的图片下载通道，下载不了链接。请改用工作区里的相对路径（source 传相对路径）。";
        }

        FetchedImage? fetched;
        try
        {
            fetched = await imageFetcher.FetchAsync(url, null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 下载失败不抛回模型链路：说清"这次没成"就够了
            logger.Warning(ex, "gallery_save 下载失败：{Url}", url);
            return $"下载这张图失败了：{ex.Message}。可以让对方重发一次，或先把图放到工作区再传相对路径。";
        }

        if (fetched is null)
        {
            return "下载这张图失败了（链接可能已过期，或图片太大）。可以让对方重发一次，" +
                   "或先把图放到工作区再传相对路径。";
        }

        return DescribeSaved(gallery.Save(fetched.Bytes, fetched.Mime, name));
    }

    private static async Task<string> SaveFromWorkspaceAsync(
        string relative,
        string? name,
        ImageGallery gallery,
        WorkspacePathResolver workspace,
        ToolCallContext context,
        ILogger logger,
        CancellationToken ct)
    {
        if (!workspace.TryResolve(context.Chat, relative, out var path, out var error))
        {
            return error!;
        }

        if (!File.Exists(path))
        {
            return $"工作区里没有这个文件：{relative}（可以用 file_list 看看有什么）";
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var mime = ImageGallery.MimeForExtension(Path.GetExtension(path));

            // 没给名字就用源文件名：把工作区的 shot.webp 存进图库，模型当然叫它 shot
            var effectiveName = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileNameWithoutExtension(path)
                : name;

            return DescribeSaved(gallery.Save(bytes, mime, effectiveName));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException ex)
        {
            logger.Warning(ex, "gallery_save 读工作区文件失败：{Path}", path);
            return $"读不了这个文件：{ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.Warning(ex, "gallery_save 读工作区文件没有权限：{Path}", path);
            return $"没有权限读这个文件：{relative}";
        }
    }

    private static string SaveFromLocalFile(
        string absolutePath, string? name, ImageGallery gallery, ILogger logger)
    {
        try
        {
            // 走 Save 而不是 TrySaveFromFile：只有 Save 会告诉你「重名之后到底叫了什么」
            var bytes = File.ReadAllBytes(absolutePath);
            var mime = ImageGallery.MimeForExtension(Path.GetExtension(absolutePath));

            var effectiveName = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileNameWithoutExtension(absolutePath)
                : name;

            return DescribeSaved(gallery.Save(bytes, mime, effectiveName));
        }
        catch (IOException ex)
        {
            logger.Warning(ex, "gallery_save 读本地图片失败：{Path}", absolutePath);
            return $"存不进图库：读不了这个文件（{Path.GetFileName(absolutePath)}）。";
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.Warning(ex, "gallery_save 读本地图片没有权限：{Path}", absolutePath);
            return $"存不进图库：没有权限读 {Path.GetFileName(absolutePath)}。";
        }
    }

    /// <summary>存好之后回给模型的那句话（带上"怎么发出去"，否则它下次还得再问一遍）。</summary>
    private static string DescribeSaved(GallerySaveResult result) =>
        $"已存入图库：{result.Name}（{FormatSize(result.Bytes)}）。发出去用 [图:{result.Name}]";

    // ───────────── 入站图片 ─────────────

    /// <summary>本轮消息里**最近**的一张图（按批内倒序找）。</summary>
    private static ImageSegment? LatestInboundImage(ToolCallContext context)
    {
        for (var i = context.Batch.Count - 1; i >= 0; i--)
        {
            var segments = context.Batch[i].Segments;
            for (var j = segments.Count - 1; j >= 0; j--)
            {
                if (segments[j] is ImageSegment image)
                {
                    return image;
                }
            }
        }

        // Batch 为空（定时任务 / 单测只给 Segments）时退一步看当前消息
        for (var j = context.Segments.Count - 1; j >= 0; j--)
        {
            if (context.Segments[j] is ImageSegment image)
            {
                return image;
            }
        }

        return null;
    }

    /// <summary>段里的 http(s) 链接（先看 <c>Url</c>，平台也可能把链接放在 <c>FileId</c> 上）。</summary>
    private static string? HttpUrlOf(ImageSegment image)
    {
        if (IsHttpUrl(image.Url))
        {
            return image.Url;
        }

        return IsHttpUrl(image.FileId) ? image.FileId : null;
    }

    /// <summary>段里直接给出来的、真实存在的本地路径（抖音侧偶见）。</summary>
    private static string? LocalPathOf(ImageSegment image)
    {
        foreach (var candidate in new[] { image.Url, image.FileId })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsHttpUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         value.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    // ───────────── 杂 ─────────────

    private static string? Deny(IPermissionGate gate, ToolCapability capability, ToolCallContext context)
    {
        var decision = gate.Check(capability, context);
        return decision.Allowed ? null : decision.Reason ?? "权限不足。";
    }

    /// <summary>字节数 → 人话（<c>12.3 KB</c>）。</summary>
    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} 字节";
        }

        var kb = bytes / 1024.0;
        return kb < 1024 ? $"{kb:F1} KB" : $"{kb / 1024.0:F1} MB";
    }
}
