using System.Net;
using System.Text;
using Serilog;
using ZipperAIQQ.Channel.QqBot;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// <c>POST /app/getAppAccessToken</c> 的解析口径：<c>expires_in</c> 缺失 / 过小时不能算出"等于没缓存"。
/// </summary>
/// <remarks>
/// 全部走**假 HttpMessageHandler**：不发真请求，断言的是真报文解析。
/// </remarks>
public sealed class QqBotTokenEndpointTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private static QqBotOptions Options => new()
    {
        AppId = "app",
        AppSecret = "secret",
    };

    [Fact]
    public async Task expires_in缺失时按文档口径兜底7200秒()
    {
        var token = await FetchAsync("""{"access_token":"tk"}""");

        // 缺失 → TryReadSeconds 给 0 → 不能原样塞进去（TimeSpan.Zero 会让每个请求都重新鉴权）
        Assert.Equal(TimeSpan.FromSeconds(QqBotToken.DefaultLifetimeSeconds), token.ExpiresIn);
        Assert.Equal("tk", token.AccessToken);
    }

    [Theory]
    [InlineData("""{"access_token":"tk","expires_in":0}""")]
    [InlineData("""{"access_token":"tk","expires_in":-5}""")]
    [InlineData("""{"access_token":"tk","expires_in":"abc"}""")]
    public async Task expires_in为0负数或非数字时同样兜底(string body)
    {
        var token = await FetchAsync(body);

        Assert.Equal(TimeSpan.FromSeconds(QqBotToken.DefaultLifetimeSeconds), token.ExpiresIn);
    }

    [Theory]
    [InlineData("""{"access_token":"tk","expires_in":7010}""", 7010)]
    [InlineData("""{"access_token":"tk","expires_in":1350}""", 1350)]
    // 官方同名不同型：也见过字符串
    [InlineData("""{"access_token":"tk","expires_in":"3600"}""", 3600)]
    public async Task 真实寿命原样保留(string body, int expectedSeconds)
    {
        var token = await FetchAsync(body);

        // 不能一律按 7200 硬算：1350 s 的 token 会被提前 1.5 小时当成"有效"，随后全是 401
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), token.ExpiresIn);
    }

    [Fact]
    public async Task 响应里没有access_token时明确报错()
    {
        var endpoint = new QqBotTokenEndpoint(
            new HttpClient(new StubHandler("""{"expires_in":7200}""")), Options, Logger);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => endpoint.FetchAsync(CancellationToken.None));

        Assert.Contains("access_token", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 非2xx按平台码翻译成通道异常()
    {
        var endpoint = new QqBotTokenEndpoint(
            new HttpClient(new StubHandler("""{"code":100007,"message":"appid invalid"}""", HttpStatusCode.Unauthorized)),
            Options,
            Logger);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => endpoint.FetchAsync(CancellationToken.None));

        // 机密不外泄：异常里不能出现 appSecret
        Assert.DoesNotContain("secret", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<QqBotToken> FetchAsync(string body)
    {
        var endpoint = new QqBotTokenEndpoint(new HttpClient(new StubHandler(body)), Options, Logger);
        return await endpoint.FetchAsync(CancellationToken.None);
    }

    private sealed class StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }
}
