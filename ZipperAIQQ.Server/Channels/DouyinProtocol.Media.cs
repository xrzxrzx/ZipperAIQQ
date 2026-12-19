using System.Text.Json.Nodes;
using ZipperAIQQ.Server.Media;

namespace ZipperAIQQ.Server.Channels;

public static partial class DouyinProtocol
{
    // ─────────────────────────── 解析：媒体结果（B4） ───────────────────────────

    /// <summary>解析 <c>media.video</c> 的结果；缺 <c>video</c> 或缺 id 返回 <c>null</c>。</summary>
    /// <param name="data"><c>result</c> 帧的 data。</param>
    /// <remarks>
    /// `playUrls` 允许为空（有些作品只有图片或已下架），此时**不算解析失败**：
    /// 调用方要能用「时长取到了、但没地址」这种中间状态说人话，而不是一律「查询失败」。
    /// </remarks>
    public static DouyinVideoInfo? ParseMediaVideo(JsonObject? data)
    {
        if (data?["video"] is not JsonObject video)
        {
            return null;
        }

        var itemId = GetNonEmpty(video, "itemId");
        if (itemId is null)
        {
            return null;
        }

        var urls = new List<string>();
        if (video["playUrls"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var url) && !string.IsNullOrWhiteSpace(url))
                {
                    urls.Add(url);
                }
            }
        }

        var images = new List<string>();
        if (video["images"] is JsonArray imageArray)
        {
            foreach (var node in imageArray)
            {
                if (node is JsonValue iv && iv.TryGetValue<string>(out var imageUrl) && !string.IsNullOrWhiteSpace(imageUrl))
                {
                    images.Add(imageUrl);
                }
            }
        }

        return new DouyinVideoInfo(
            itemId,
            GetNonEmpty(video, "title") ?? string.Empty,
            GetLong(video, "durationMs") ?? 0,
            urls,
            images,
            GetBool(video, "isNote") ?? false);
    }

    /// <summary>解析 <c>media.frames</c> 的结果；有任何一帧解不出来就整体 <c>null</c>。</summary>
    /// <param name="data"><c>result</c> 帧的 data。</param>
    /// <remarks>
    /// 为什么坏一帧就整体失败：少一张的批次会被上层当成"这段视频就这样"，
    /// 而时间戳与张数的不一致最难被发现（模型会说「第 3 张是…」然后指向不存在的图）。
    /// </remarks>
    public static DouyinVideoFrames? ParseMediaFrames(JsonObject? data)
    {
        if (data?["frames"] is not JsonArray array || array.Count == 0)
        {
            return null;
        }

        var frames = new List<DouyinVideoFrame>(array.Count);
        foreach (var node in array)
        {
            if (node is not JsonObject frame)
            {
                return null;
            }

            var base64 = GetNonEmpty(frame, "jpegBase64") ?? GetNonEmpty(frame, "jpeg");
            if (base64 is null)
            {
                return null;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                return null;
            }

            if (bytes.Length == 0)
            {
                return null;
            }

            frames.Add(new DouyinVideoFrame(frames.Count, GetLong(frame, "atMs") ?? 0, bytes));
        }

        return new DouyinVideoFrames(
            GetLong(data, "durationMs") ?? 0,
            (int)(GetLong(data, "width") ?? 0),
            (int)(GetLong(data, "height") ?? 0),
            frames);
    }

    /// <summary>解析 <c>media.audio</c> 的结果；缺 WAV 或缺时间区间返回 <c>null</c>。</summary>
    /// <param name="data"><c>result</c> 帧的 data。</param>
    public static DouyinAudioSlice? ParseMediaAudio(JsonObject? data)
    {
        var base64 = GetNonEmpty(data, "wav");
        if (base64 is null)
        {
            return null;
        }

        byte[] wav;
        try
        {
            wav = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }

        // 44 字节是 RIFF 头本身：比它还短就不可能是音频
        if (wav.Length <= 44)
        {
            return null;
        }

        var startMs = GetLong(data, "startMs") ?? 0;
        var endMs = GetLong(data, "endMs") ?? 0;
        if (endMs <= startMs)
        {
            return null;
        }

        var sampleRate = (int)(GetLong(data, "sampleRate") ?? 0);

        return new DouyinAudioSlice(
            wav,
            sampleRate > 0 ? sampleRate : 16_000,
            startMs,
            endMs,
            GetLong(data, "durationMs") ?? 0);
    }
}
