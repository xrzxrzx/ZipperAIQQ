using System.Text.Json.Serialization;

namespace ZipperAIQQ.Channel.QqBot.Dto;

/// <summary>
/// <c>GET /v2/groups/{group_openid}/bot_state</c> 的返回（实测 200 可用）。
/// </summary>
/// <remarks>
/// <para>
/// ★ 一个接口回答四件事（实测）：① 机器人**在该群**的身份 <c>member_openid</c>；
/// ② 进群时间；③ <c>allow_proactive_msg</c>（主动消息开关，实测当前 false）；
/// ④ <c>recv_msg_setting</c>（全量接收，实测 <c>all</c>）。
/// </para>
/// <para>
/// ⚠️ <c>member_openid</c> 与 READY 里的 <c>user.id</c> **不是同一个东西**：
/// 前者是群内身份，后者是机器人全局账号。自激过滤要用前者，别混用。
/// </para>
/// </remarks>
public sealed record QqBotBotStateDto
{
    /// <summary>机器人**在该群**的 member_openid（自激过滤用）。</summary>
    [JsonPropertyName("member_openid")]
    public string? MemberOpenId { get; init; }

    /// <summary>进群时间（ISO 8601 带时区）。</summary>
    [JsonPropertyName("joined_at")]
    public string? JoinedAt { get; init; }

    /// <summary>该群是否允许机器人主动发言。</summary>
    [JsonPropertyName("allow_proactive_msg")]
    public bool AllowProactiveMsg { get; init; }

    /// <summary>消息接收设置（实测 <c>all</c>）。</summary>
    [JsonPropertyName("recv_msg_setting")]
    public string? RecvMsgSetting { get; init; }

    /// <summary>机器人在群里的角色（owner / admin / member）。</summary>
    [JsonPropertyName("member_role")]
    public string? MemberRole { get; init; }
}
