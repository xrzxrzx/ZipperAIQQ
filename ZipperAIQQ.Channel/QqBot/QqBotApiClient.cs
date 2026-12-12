using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.QqBot.Dto;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// 官方 v2 HTTP API（发消息 / 上传 / 只读查询）。
/// </summary>
/// <remarks>
/// 抽成接口是为了让通道的单测能塞假实现 —— 验收要求「测试里不许发真实网络请求」。
/// </remarks>
public interface IQqBotApiClient
{
    /// <summary><c>GET /gateway/bot</c>：取网关地址。</summary>
    Task<QqBotGatewayInfo> GetGatewayAsync(CancellationToken ct);

    /// <summary>发一条消息（<c>POST /v2/groups|users/{openid}/messages</c>）。</summary>
    Task<QqBotSendResponse> SendMessageAsync(bool isGroup, string openId, JsonObject body, CancellationToken ct);

    /// <summary>把公网 URL 转存成 <c>file_info</c>（<c>POST /v2/groups|users/{openid}/files</c>）。</summary>
    Task<QqBotMediaUploadResult> UploadFileAsync(
        bool isGroup, string openId, int fileType, string url, CancellationToken ct);

    /// <summary><c>GET /v2/groups/{openid}/info</c>（实测 200 可用）。</summary>
    Task<QqBotGroupInfoDto?> GetGroupInfoAsync(string groupOpenId, CancellationToken ct);

    /// <summary><c>GET /v2/groups/{openid}/bot_state</c>（实测 200 可用）。</summary>
    Task<QqBotBotStateDto?> GetBotStateAsync(string groupOpenId, CancellationToken ct);

    /// <summary><c>GET /v2/users/{openid}/info</c>（实测 200 可用）。</summary>
    Task<QqBotUserInfoDto?> GetUserInfoAsync(string userOpenId, CancellationToken ct);
}

/// <summary>
/// <see cref="IQqBotApiClient"/> 的实现：一条 <c>HttpClient</c> + 按 <c>QQBot &lt;token&gt;</c> 鉴权。
/// </summary>
/// <remarks>
/// <para>
/// <b>失败一律抛语义异常</b>（由 <see cref="QqBotFailureMapper"/> 定类型），不返回 <c>null</c> 冒充成功 ——
/// 静默吞掉会让模型以为发出去了（FR-2.3）。
/// </para>
/// <para>
/// 只读接口的"查不到"用 <c>null</c> 表示（平台回 404 时），因为对调用方来说
/// 「这个群/这个人不存在」与「查不到」是同一个意思，不需要区分成异常。
/// </para>
/// </remarks>
public sealed class QqBotApiClient : IQqBotApiClient
{
    private const string Platform = QqBotChannel.PlatformName;

    private readonly HttpClient _http;
    private readonly QqBotOptions _options;
    private readonly IQqBotTokenSource _auth;
    private readonly ILogger _logger;

    public QqBotApiClient(HttpClient http, QqBotOptions options, IQqBotTokenSource auth, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(logger);

        _http = http;
        _options = options;
        _auth = auth;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<QqBotGatewayInfo> GetGatewayAsync(CancellationToken ct)
    {
        var node = await CallAsync(HttpMethod.Get, "/gateway/bot", null, ct).ConfigureAwait(false);

        return new QqBotGatewayInfo
        {
            Url = QqBotJson.ReadOptional(node, "url") ?? string.Empty,
            Shards = QqBotJson.ReadInt(node, "shards") ?? 1,
        };
    }

    /// <inheritdoc />
    public async Task<QqBotSendResponse> SendMessageAsync(
        bool isGroup, string openId, JsonObject body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(openId);
        ArgumentNullException.ThrowIfNull(body);

        var path = isGroup
            ? $"/v2/groups/{Uri.EscapeDataString(openId)}/messages"
            : $"/v2/users/{Uri.EscapeDataString(openId)}/messages";

        var node = await CallAsync(HttpMethod.Post, path, body, ct).ConfigureAwait(false);

        return new QqBotSendResponse
        {
            Id = QqBotJson.ReadOptional(node, "id"),
            RefIdx = QqBotJson.ReadOptional(node?["ext_info"], "ref_idx"),
        };
    }

    /// <inheritdoc />
    public async Task<QqBotMediaUploadResult> UploadFileAsync(
        bool isGroup, string openId, int fileType, string url, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(openId);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        var path = isGroup
            ? $"/v2/groups/{Uri.EscapeDataString(openId)}/files"
            : $"/v2/users/{Uri.EscapeDataString(openId)}/files";

        var body = QqBotMessageComposer.UploadFileBody(fileType, url);
        var node = await CallAsync(HttpMethod.Post, path, body, ct).ConfigureAwait(false);

        return new QqBotMediaUploadResult
        {
            FileInfo = QqBotJson.ReadOptional(node, "file_info"),
            FileUuid = QqBotJson.ReadOptional(node, "file_uuid"),
            TtlSeconds = QqBotJson.TryReadSeconds(node, "ttl"),
        };
    }

    /// <inheritdoc />
    public Task<QqBotGroupInfoDto?> GetGroupInfoAsync(string groupOpenId, CancellationToken ct) =>
        ReadAsync<QqBotGroupInfoDto>($"/v2/groups/{Uri.EscapeDataString(groupOpenId)}/info", ct);

    /// <inheritdoc />
    public Task<QqBotBotStateDto?> GetBotStateAsync(string groupOpenId, CancellationToken ct) =>
        ReadAsync<QqBotBotStateDto>($"/v2/groups/{Uri.EscapeDataString(groupOpenId)}/bot_state", ct);

    /// <inheritdoc />
    public Task<QqBotUserInfoDto?> GetUserInfoAsync(string userOpenId, CancellationToken ct) =>
        ReadAsync<QqBotUserInfoDto>($"/v2/users/{Uri.EscapeDataString(userOpenId)}/info", ct);

    private async Task<T?> ReadAsync<T>(string path, CancellationToken ct)
        where T : class
    {
        try
        {
            var node = await CallAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
            return node is null ? null : System.Text.Json.JsonSerializer.Deserialize<T>(node);
        }
        catch (TargetInvalidException)
        {
            // 404 之类：对调用方就是"没有这个对象"
            return null;
        }
    }
    /// <summary>
    /// 一次 API 调用：带鉴权头 → 解析错误码 → 非 2xx 抛语义异常。
    /// </summary>
    /// <remarks>
    /// 401 会先作废缓存的 token 再抛 —— 下一次调用自然重取，不必让上层专门处理。
    /// </remarks>
    private async Task<JsonNode?> CallAsync(
        HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        var uri = new Uri(_options.ApiBase.TrimEnd('/') + path);
        var token = await _auth.GetTokenAsync(ct).ConfigureAwait(false);

        using var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Authorization", $"QQBot {token}");

        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _auth.Invalidate();
            }

            var code = QqBotJson.TryReadApiCode(text);
            var message = QqBotJson.ReadOptional(SafeParse(text), "message");

            _logger.Warning(
                "QQ 官方 API {Method} {Path} 失败：HTTP {Status} / code {Code}",
                method.Method, path, (int)response.StatusCode, code);

            throw QqBotFailureMapper.ToException(Platform, code, (int)response.StatusCode, message);
        }

        return string.IsNullOrWhiteSpace(text) ? null : SafeParse(text);
    }

    private static JsonNode? SafeParse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
