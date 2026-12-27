using System.Net;
using System.Net.Http.Headers;
using Serilog;
using ZipperAIQQ.Server.Media;

namespace ZipperAIQQ.Tests.Server;

public sealed class HttpImageFetcherTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    [Fact]
    public void Public_target_policy_blocks_private_and_non_public_addresses()
    {
        IPAddress[] blocked =
        [
            new IPAddress(new byte[] { 127, 0, 0, 1 }), new IPAddress(new byte[] { 10, 0, 0, 1 }),
            new IPAddress(new byte[] { 100, 64, 0, 1 }), new IPAddress(new byte[] { 169, 254, 169, 254 }),
            new IPAddress(new byte[] { 172, 16, 0, 1 }), new IPAddress(new byte[] { 192, 168, 1, 1 }),
            new IPAddress(new byte[] { 192, 0, 2, 1 }), new IPAddress(new byte[] { 198, 18, 0, 1 }),
            new IPAddress(new byte[] { 198, 19, 255, 1 }), new IPAddress(new byte[] { 198, 51, 100, 1 }),
            new IPAddress(new byte[] { 203, 0, 113, 1 }), new IPAddress(new byte[] { 224, 0, 0, 1 }),
            IPAddress.IPv6Loopback, IPAddress.Parse("fe80::1"),
            IPAddress.Parse("fc00::1"), IPAddress.Parse("::ffff:127.0.0.1"),
        ];
        Assert.All(blocked, address => Assert.False(HttpImageFetcher.IsPublicAddress(address)));
        Assert.True(HttpImageFetcher.IsPublicAddress(IPAddress.Parse("93.184.216.34")));
    }

    [Fact]
    public async Task Redirect_to_loopback_is_never_followed_or_requested()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("http://127.0.0.1/secret") },
        });
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        var fetcher = new HttpImageFetcher(http, Logger);

        var image = await fetcher.FetchAsync("https://93.184.216.34/image.jpg", null);

        Assert.Null(image);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Private_literal_and_unsafe_scheme_are_rejected_without_sending()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("不得发送请求"));
        using var http = new HttpClient(handler);
        var fetcher = new HttpImageFetcher(http, Logger);

        Assert.Null(await fetcher.FetchAsync("http://169.254.169.254/latest/meta-data/", null));
        Assert.Null(await fetcher.FetchAsync("file:///etc/passwd", null));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Public_image_is_downloaded_and_detected_by_magic_bytes()
    {
        var bytes = "GIF89a-test"u8.ToArray();
        var handler = new StubHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) },
            response => response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/gif"));
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        var fetcher = new HttpImageFetcher(http, Logger);

        var image = await fetcher.FetchAsync("https://93.184.216.34/image.jpg", null);

        Assert.NotNull(image);
        Assert.Equal("image/gif", image!.Mime);
        Assert.Equal(bytes, image.Bytes);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        private readonly Action<HttpResponseMessage> _headers;

        public StubHandler(
            Func<HttpRequestMessage, HttpResponseMessage> respond,
            Action<HttpResponseMessage>? headers = null)
        {
            _respond = respond;
            _headers = headers ?? (_ => { });
        }

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls += 1;
            var response = _respond(request);
            _headers(response);
            return Task.FromResult(response);
        }
    }
}
