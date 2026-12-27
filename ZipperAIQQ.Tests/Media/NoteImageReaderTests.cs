using SkiaSharp;

namespace ZipperAIQQ.Tests.Media;

/// <summary>从服务公开入口验证图文读取。所有 HTTP 响应均在内存构造，不访问真实 CDN。</summary>
public sealed class NoteImageReaderTests
{
    private const int Limit = 8 * 1024 * 1024;

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task FramesAsync_UnknownLength_ProbesAtMostOneExtraByte(int delta, bool succeeds)
    {
        var stream = new ProbeStream(Png(16, 8), Limit + delta);
        using var http = new HttpClient(new Handler(_ => Body(stream)));
        var service = VideoReadServiceTests.CreateNoteService(http, 1);

        var result = await service.FramesAsync("sample", [0]);

        Assert.Equal(succeeds, result.Error is null);
        Assert.Equal(Limit + delta, stream.ReadBytes);
        Assert.True(stream.IsDisposed);
        if (succeeds)
        {
            using var bitmap = SKBitmap.Decode(Assert.Single(result.Frames).Bytes);
            Assert.Equal(16, bitmap.Width);
        }
        else
        {
            Assert.Contains("单图", result.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FramesAsync_DeclaredOversize_SkipsBeforeBodyRead()
    {
        var stream = new ProbeStream([], Limit + 10);
        using var http = new HttpClient(new Handler(_ => Body(stream, Limit + 10)));
        var service = VideoReadServiceTests.CreateNoteService(http, 1);

        var result = await service.FramesAsync("sample", [0]);

        Assert.NotNull(result.Error);
        Assert.Equal(0, stream.ReadBytes);
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task FramesAsync_FalseSmallLength_ChargesFailedReadsToBatch()
    {
        var streams = new List<ProbeStream>();
        using var http = new HttpClient(new Handler(_ =>
        {
            var stream = new ProbeStream([], Limit * 3);
            streams.Add(stream);
            return Body(stream, 1);
        }));
        var service = VideoReadServiceTests.CreateNoteService(http, 16);

        var result = await service.FramesAsync("sample", [0]);

        Assert.Contains("累计输入", result.Error, StringComparison.Ordinal);
        Assert.Equal(4, streams.Count);
        Assert.All(streams, stream => Assert.True(stream.IsDisposed));
        Assert.Equal(32 * 1024 * 1024 + 1, streams.Sum(s => s.ReadBytes));
    }

    [Fact]
    public async Task FramesAsync_MixedBatch_ResizesFlattensAndKeepsOriginalIndex()
    {
        var handler = new Handler(index => index switch
        {
            0 => new ByteArrayContent([0, 1]),
            1 => new ByteArrayContent(Png(480, 180)),
            _ => throw new HttpRequestException("private-signature"),
        });
        using var http = new HttpClient(handler);
        var service = VideoReadServiceTests.CreateNoteService(http, 4, 3);

        var result = await service.FramesAsync("sample", [0]);

        Assert.Null(result.Error);
        var frame = Assert.Single(result.Frames);
        Assert.Equal(1, frame.Index);
        Assert.Equal("image/jpeg", frame.Mime);
        Assert.Equal(0xff, frame.Bytes[0]);
        Assert.Equal(0xd8, frame.Bytes[1]);
        using var bitmap = SKBitmap.Decode(frame.Bytes);
        Assert.Equal((240, 90), (bitmap.Width, bitmap.Height));
        Assert.True(bitmap.GetPixel(0, 0).Red > 245);
        Assert.Contains("跳过 2 张", result.Note, StringComparison.Ordinal);
        Assert.Contains("末尾 1 张未取", result.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("private-signature", result.Note, StringComparison.Ordinal);
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData(8193, 1)]
    [InlineData(4001, 4000)]
    public async Task FramesAsync_OversizeDimensions_RejectsBeforeDecode(int width, int height)
    {
        // GIF 逻辑画布尺寸与图像尺寸独立；仅需一个像素的图像即可声明大画布。
        var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        BitConverter.GetBytes((ushort)width).CopyTo(gif, 6);
        BitConverter.GetBytes((ushort)height).CopyTo(gif, 8);
        using var http = new HttpClient(new Handler(_ => new ByteArrayContent(gif)));
        var service = VideoReadServiceTests.CreateNoteService(http, 1);

        var result = await service.FramesAsync("sample", [0]);

        Assert.Contains("尺寸超限", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FramesAsync_ExternalCancellationDuringBody_PropagatesAndReleasesStream()
    {
        using var cts = new CancellationTokenSource();
        var stream = new ProbeStream([], 100, cts.Cancel);
        using var http = new HttpClient(new Handler(_ => Body(stream)));
        var service = VideoReadServiceTests.CreateNoteService(http, 2);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.FramesAsync("sample", [0], cts.Token));

        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task FramesAsync_BodyTimeout_DoesNotDiscardOtherFrames()
    {
        var stream = new ProbeStream([], 1, () => throw new TaskCanceledException());
        using var http = new HttpClient(new Handler(i => i == 0 ? Body(stream) : new ByteArrayContent(Png(8, 8))));
        var service = VideoReadServiceTests.CreateNoteService(http, 2);

        var result = await service.FramesAsync("sample", [0]);

        Assert.True(stream.IsDisposed);
        Assert.Equal(1, Assert.Single(result.Frames).Index);
        Assert.Contains("取图超时", result.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FramesAsync_StalledBody_BatchDeadlineCancelsReadAndStopsNextRequest()
    {
        // 走生产入口允许的最短整组时限；慢流自身不抛超时，必须由服务传入的令牌唤醒。
        var slow = new StalledStream();
        var handler = new Handler(i => i == 1 ? Body(slow) : new ByteArrayContent(Png(8, 8)));
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var service = VideoReadServiceTests.CreateNoteService(http, 3, timeoutSeconds: 5);

        var result = await service.FramesAsync("sample", [0]).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(slow.WasCancelled);
        Assert.True(slow.IsDisposed);
        Assert.Equal(2, handler.Calls);
        Assert.Null(result.Error);
        Assert.Equal(0, Assert.Single(result.Frames).Index);
        Assert.Contains("第 2 张：取图超时", result.Note, StringComparison.Ordinal);
        Assert.Contains("第 3 张起：整组超时", result.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FramesAsync_DownloadFailure_ReturnsSanitizedDownloadReason()
    {
        using var http = new HttpClient(new Handler(_ => throw new HttpRequestException("private-signature")));
        var service = VideoReadServiceTests.CreateNoteService(http, 1);

        var result = await service.FramesAsync("sample", [0]);

        Assert.Empty(result.Frames);
        Assert.Contains("第 1 张：下载失败", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("private-signature", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FramesAsync_SixteenDetailedImages_LimitsEncodedOutputAcrossFrames()
    {
        // 高频图案避免单色测试图过度压缩，确保先撞输出预算而不是输入预算。
        using var bitmap = new SKBitmap(1080, 1400, SKColorType.Bgra8888, SKAlphaType.Opaque);
        new Random(17).NextBytes(bitmap.GetPixelSpan());
        using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        var bytes = jpeg.ToArray();
        Assert.True(bytes.Length * 16 < 32 * 1024 * 1024);
        using var http = new HttpClient(new Handler(_ => new ByteArrayContent(bytes)));
        var service = VideoReadServiceTests.CreateNoteService(http, 16, width: 1080);

        var result = await service.FramesAsync("sample", [0]);

        Assert.Null(result.Error);
        Assert.Contains("累计输出", result.Note, StringComparison.Ordinal);
        Assert.InRange(result.Frames.Count, 1, 15);
        Assert.InRange(result.Frames.Sum(frame => frame.Bytes.Length), 1, 12 * 1024 * 1024);
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Transparent);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static StreamContent Body(Stream stream, long? length = null)
    {
        var body = new StreamContent(stream);
        body.Headers.ContentLength = length;
        return body;
    }

    private sealed class Handler(Func<int, HttpContent> content) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = content(Calls++) });
    }

    private sealed class StalledStream : MemoryStream
    {
        public bool WasCancelled { get; private set; }
        public bool IsDisposed { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
            finally
            {
                WasCancelled = cancellationToken.IsCancellationRequested;
            }
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ProbeStream(byte[] prefix, int length, Action? onRead = null) : Stream
    {
        public int ReadBytes { get; private set; }
        public bool IsDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            var size = Math.Min(length - ReadBytes, buffer.Length);
            buffer.Span[..size].Clear();
            if (ReadBytes < prefix.Length)
            {
                prefix.AsSpan(ReadBytes, Math.Min(prefix.Length - ReadBytes, size)).CopyTo(buffer.Span);
            }

            ReadBytes += size;
            return ValueTask.FromResult(size);
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
