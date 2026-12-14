using Serilog;

namespace ZipperAIQQ.Server.Channels;

public sealed partial class DouyinChannel
{
    // ─────────────────────────── IDouyinMediaSource（B4 视频媒体） ───────────────────────────

    /// <inheritdoc />
    bool Media.IDouyinMediaSource.IsReady => !_disposed && _connection is not null && _options.Enabled;

    /// <inheritdoc />
    string Media.IDouyinMediaSource.NotReadyReason
    {
        get
        {
            if (_disposed)
            {
                return "抖音通道已释放。";
            }

            if (!_options.Enabled)
            {
                return "抖音接入已停用（客户端「第三方平台接入」里可以打开）。";
            }

            return _connection is null
                ? "抖音未连接：浏览器底座还没连上 /ws/channel（视频工具暂时不可用）。"
                : string.Empty;
        }
    }

    /// <inheritdoc />
    async Task<Media.DouyinVideoInfo> Media.IDouyinMediaSource.ResolveVideoAsync(
        string itemId, int timeoutMs, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        // 与抽帧/抽音同口径：sidecar 的 timeout 管它自己的动作，服务端多等宽限的那一段，
        // 否则服务端先超时、sidecar 随后回来的 result 落进「无人等待」被丢（白打一次平台接口）
        var payload = new System.Text.Json.Nodes.JsonObject { ["itemId"] = itemId };
        var result = await QueryAsync(
                DouyinFrameTypes.MediaVideo, "视频详情", payload, timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        return DouyinProtocol.ParseMediaVideo(result.Data)
               ?? throw new InvalidOperationException(
                   "抖音视频详情响应解析失败（sidecar 没回 video 或缺 id）。");
    }

    /// <inheritdoc />
    async Task<Media.DouyinVideoFrames> Media.IDouyinMediaSource.CaptureFramesAsync(
        string itemId,
        IReadOnlyList<long> timesMs,
        int maxWidth,
        int maxVideoBytes,
        int timeoutMs,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentNullException.ThrowIfNull(timesMs);

        if (timesMs.Count == 0)
        {
            throw new ArgumentException("抽帧时间点是空的。", nameof(timesMs));
        }

        var times = new System.Text.Json.Nodes.JsonArray();
        foreach (var t in timesMs)
        {
            times.Add(t);
        }

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["itemId"] = itemId,
            ["timesMs"] = times,
            ["maxWidth"] = maxWidth,
            ["maxVideoBytes"] = maxVideoBytes,
            ["timeoutMs"] = timeoutMs,
        };

        var result = await QueryAsync(
                DouyinFrameTypes.MediaFrames, "视频抽帧", payload, timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        var frames = DouyinProtocol.ParseMediaFrames(result.Data)
                     ?? throw new InvalidOperationException(
                         "抖音抽帧响应解析失败（sidecar 回了图但解不出 base64）。");

        _logger.Debug(
            "抖音抽帧完成：id={ItemId} 张数={Count} 尺寸={Width}x{Height} 时长={DurationMs}ms",
            itemId, frames.Frames.Count, frames.Width, frames.Height, frames.DurationMs);

        return frames;
    }

    /// <inheritdoc />
    async Task<Media.DouyinAudioSlice> Media.IDouyinMediaSource.ExtractAudioAsync(
        string itemId,
        long startMs,
        long endMs,
        int maxVideoBytes,
        int timeoutMs,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        if (endMs <= startMs)
        {
            throw new ArgumentException($"音频区间不合法：{startMs}–{endMs} 毫秒。", nameof(endMs));
        }

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["itemId"] = itemId,
            ["startMs"] = startMs,
            ["endMs"] = endMs,
            ["maxVideoBytes"] = maxVideoBytes,
            ["timeoutMs"] = timeoutMs,
        };

        var result = await QueryAsync(
                DouyinFrameTypes.MediaAudio, "视频音频", payload, timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        return DouyinProtocol.ParseMediaAudio(result.Data)
               ?? throw new InvalidOperationException(
                   "抖音音频响应解析失败（sidecar 没回 wav 或时间区间不合法）。");
    }
}
