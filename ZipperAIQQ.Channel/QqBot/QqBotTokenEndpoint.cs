using System.Text;
using System.Text.Json.Nodes;
using Serilog;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// <c>POST /app/getAppAccessToken</c>：AppID + AppSecret → access_token。
/// </summary>
/// <remarks>
/// <para>
/// 请求体 <c>{"appId":..,"clientSecret":..}</c>；返回 <c>{access_token, expires_in}</c>。
/// </para>
/// <para>
/// ⚠️ AppSecret 只出现在请求体里，**任何日志 / 异常消息都不得包含它**；
/// 失败时也不回显响应原文（某些错误体可能把请求参数带回来）。
/// </para>
/// </remarks>
public sealed class QqBotTokenEndpoint : IQqBotTokenEndpoint
{
    private readonly HttpClient _http;
    private readonly QqBotOptions _options;
    private readonly ILogger _logger;

    public QqBotTokenEndpoint(HttpClient http, QqBotOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _http = http;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<QqBotToken> FetchAsync(CancellationToken ct)
    {
        if (!_options.IsConfigured)
        {
            throw new InvalidOperationException(
                "QQ 官方通道缺少 appId / appSecret（ZIPPER_QQBOT_APPID / ZIPPER_QQBOT_SECRET）。");
        }

        var url = $"{_options.ApiBase.TrimEnd('/')}/app/getAppAccessToken";
        var body = new JsonObject
        {
            ["appId"] = _options.AppId,
            ["clientSecret"] = _options.AppSecret,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw QqBotFailureMapper.ToException(
                QqBotChannel.PlatformName,
                QqBotJson.TryReadApiCode(text),
                (int)response.StatusCode,
                "取 access_token 失败");
        }

        var node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        var token = QqBotJson.ReadOptional(node, "access_token");
        var seconds = QqBotJson.TryReadSeconds(node, "expires_in");

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("取 access_token 的响应里没有 access_token 字段。");
        }

        _logger.Debug("已取得 QQ 官方 access_token（剩余寿命 {Seconds} 秒）", seconds);
        return new QqBotToken(token, TimeSpan.FromSeconds(seconds));
    }
}
