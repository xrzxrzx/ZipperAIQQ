using Serilog;
using SkiaSharp;
using ZipperAIQQ.Agent.Media;

namespace ZipperAIQQ.Server.Media;

/// <summary>顺序处理图文图片。预算属于一次调用，失败项也扣除已读字节。</summary>
internal sealed class NoteImageReader(HttpClient http, ILogger logger)
{
    private const int MaxImageBytes = 8 * 1024 * 1024;
    private const int MaxInputBytes = 32 * 1024 * 1024;
    private const int MaxOutputBytes = 12 * 1024 * 1024;
    private const int MaxPixels = 16_000_000;
    private const int MaxSide = 8192;

    /// <summary>只返回已验证并重新编码的帧；保留跳过原因和原始位置，避免把缺页当成完整作品。</summary>
    internal async Task<VideoFramesOutcome> ReadAsync(
        IReadOnlyList<string> urls, int cap, int width, int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (urls.Count == 0)
        {
            return VideoFramesOutcome.Failed("这条图文作品没有可取到的图片地址。");
        }

        using var batch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        batch.CancelAfter(timeoutMs);
        var budget = new InputBudget();
        var remainingOutput = MaxOutputBytes;
        var frames = new List<VideoFrameImage>();
        var skipped = new List<string>();
        var count = Math.Min(urls.Count, cap);
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (batch.IsCancellationRequested || budget.Left == 0 || remainingOutput == 0)
            {
                var reason = batch.IsCancellationRequested ? "整组超时" : budget.Left == 0 ? "累计输入已达上限" : "累计输出已达上限";
                skipped.Add($"从第 {i + 1} 张起：{reason}");
                break;
            }

            using var single = CancellationTokenSource.CreateLinkedTokenSource(batch.Token);
            single.CancelAfter(TimeSpan.FromSeconds(30));
            var before = budget.Left;
            string failure;
            try
            {
                var (bytes, error) = await LoadAsync(urls[i], budget, width, remainingOutput, single.Token)
                    .ConfigureAwait(false);
                single.Token.ThrowIfCancellationRequested();
                if (bytes is not null)
                {
                    remainingOutput -= bytes.Length;
                    frames.Add(new VideoFrameImage(i, 0, bytes, "image/jpeg"));
                    continue;
                }

                failure = error;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                failure = "取图超时";
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                // HTTP 异常文本可能带完整签名地址，日志和模型摘要均不带异常原文。
                failure = ex is HttpRequestException or IOException ? "下载失败" : "图片处理失败";
            }

            skipped.Add($"第 {i + 1} 张：{failure}");
            logger.Warning("图文跳过第 {Position} 张，已读 {Bytes} 字节：{Reason}", i + 1, before - budget.Left, failure);
        }

        ct.ThrowIfCancellationRequested();
        var note = $"图文共 {urls.Count} 张，按原顺序提供 {frames.Count} 张。";
        if (count < urls.Count)
        {
            note += $"张数上限 {cap}，末尾 {urls.Count - count} 张未取。";
        }

        if (skipped.Count > 0)
        {
            note += $"跳过 {count - frames.Count} 张：{string.Join("；", skipped)}。";
        }

        return frames.Count == 0 ? VideoFramesOutcome.Failed(note) : new VideoFramesOutcome(frames, note, null);
    }

    private async Task<(byte[]? Bytes, string Error)> LoadAsync(
        string url, InputBudget budget, int width, int remainingOutput, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var limit = Math.Min(MaxImageBytes, budget.Left);
        var tooLarge = limit < MaxImageBytes ? "超过剩余输入预算" : "超过单图 8 MiB 上限";
        if (response.Content.Headers.ContentLength > limit)
        {
            return (null, tooLarge);
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var block = new byte[64 * 1024];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var size = Math.Min(block.Length, limit - (int)buffer.Length + 1);
            var read = await stream.ReadAsync(block.AsMemory(0, size), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            // 最多多探测一个字节以区分恰好到限和溢出，不把它加入待解码缓冲。
            budget.Left = Math.Max(0, budget.Left - read);
            if (buffer.Length + read > limit)
            {
                return (null, tooLarge);
            }

            buffer.Write(block, 0, read);
        }

        ct.ThrowIfCancellationRequested();
        buffer.Position = 0;
        return Encode(buffer, width, remainingOutput);
    }

    private static (byte[]? Bytes, string Error) Encode(Stream stream, int maxWidth, int remainingOutput)
    {
        using var codec = SKCodec.Create(stream);
        if (codec is null)
        {
            return (null, "无法识别图片");
        }

        var (w, h) = (codec.Info.Width, codec.Info.Height);
        if (w is <= 0 or > MaxSide || h is <= 0 or > MaxSide || (long)w * h > MaxPixels)
        {
            return (null, "图片尺寸超限");
        }

        using var source = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (codec.GetPixels(source.Info, source.GetPixels()) != SKCodecResult.Success)
        {
            return (null, "图片解码失败");
        }

        var origin = codec.EncodedOrigin;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (orientedWidth, orientedHeight) = swap ? (h, w) : (w, h);
        var width = Math.Min(maxWidth, orientedWidth);
        var height = Math.Max(1, (int)Math.Round((double)width * orientedHeight / orientedWidth));
        using var target = new SKBitmap(width, height);
        using var canvas = new SKCanvas(target);
        canvas.Clear(SKColors.White);
        canvas.Scale((float)width / orientedWidth, (float)height / orientedHeight);
        canvas.Translate(orientedWidth / 2f, orientedHeight / 2f);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.BottomRight: canvas.RotateDegrees(180); break;
            case SKEncodedOrigin.BottomLeft: canvas.Scale(1, -1); break;
            case SKEncodedOrigin.LeftTop: canvas.RotateDegrees(90); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.RightTop: canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom: canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.LeftBottom: canvas.RotateDegrees(-90); break;
        }

        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, -w / 2f, -h / 2f, new SKSamplingOptions(SKFilterMode.Linear));
        using var encoded = target.Encode(SKEncodedImageFormat.Jpeg, 85);
        if (encoded is null || encoded.Size == 0)
        {
            return (null, "图片编码失败");
        }

        return encoded.Size > remainingOutput ? (null, "超过累计输出预算") : (encoded.ToArray(), string.Empty);
    }

    private sealed class InputBudget
    {
        internal int Left { get; set; } = MaxInputBytes;
    }
}
