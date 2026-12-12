using System.Text.Json.Serialization;

namespace ZipperAIQQ.Channel.QqBot.Dto;

/// <summary><c>GET /gateway/bot</c> 的返回。</summary>
/// <remarks>
/// 实测：<c>url=wss://api.sgroup.qq.com/websocket</c>、<c>shards=1</c>，
/// 另有 <c>session_start_limit{total,remaining,reset_after,max_concurrency}</c>（本期不用）。
/// </remarks>
public sealed record QqBotGatewayInfo
{
    /// <summary>网关地址（**与 API 域名不同**，别写死成 api.bot.qq.com）。</summary>
    [JsonPropertyName("url")]
    public string Url { get; init; } = string.Empty;

    /// <summary>分片数（实测 1）。</summary>
    [JsonPropertyName("shards")]
    public int Shards { get; init; } = 1;
}
