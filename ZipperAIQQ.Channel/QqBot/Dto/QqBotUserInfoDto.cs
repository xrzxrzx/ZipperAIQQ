using System.Text.Json.Serialization;

namespace ZipperAIQQ.Channel.QqBot.Dto;

/// <summary>
/// <c>GET /v2/users/{user_openid}/info</c> 的返回（实测 200 可用）。
/// </summary>
/// <remarks>
/// 官方平台**没有好友列表接口**（6 条路径全 404），所以"补昵称"只能靠这个接口：
/// 已知 openid 才查得到名字。顺带能拿到 <c>allow_proactive_msg</c>（发送前预检）。
/// </remarks>
public sealed record QqBotUserInfoDto
{
    /// <summary>用户名（昵称）。</summary>
    [JsonPropertyName("username")]
    public string? Username { get; init; }

    /// <summary>头像地址。</summary>
    [JsonPropertyName("avatar")]
    public string? Avatar { get; init; }

    /// <summary>该用户是否允许机器人主动发消息。</summary>
    [JsonPropertyName("allow_proactive_msg")]
    public bool AllowProactiveMsg { get; init; }
}
