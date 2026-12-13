using System.Text.Json.Serialization;

namespace ZipperAIQQ.Channel.QqBot.Dto;

/// <summary>
/// <c>GET /v2/groups/{group_openid}/info</c> 的返回（实测 200 可用）。
/// </summary>
/// <remarks>
/// 实测字段：<c>group_name</c>、<c>group_member_num</c>、<c>group_finger_memo</c>、
/// <c>group_tags</c>、<c>union_group_openid</c>。**没有"群上限人数"** —— 所以映射到
/// <c>GroupInfo.MaxMemberCount</c> 时只能填 0（未知）。
/// </remarks>
public sealed record QqBotGroupInfoDto
{
    /// <summary>群 openid。</summary>
    [JsonPropertyName("group_openid")]
    public string? GroupOpenId { get; init; }

    /// <summary>群名（实测"机器人🤖"这类真名）。</summary>
    [JsonPropertyName("group_name")]
    public string? GroupName { get; init; }

    /// <summary>群成员数。</summary>
    [JsonPropertyName("group_member_num")]
    public int GroupMemberNum { get; init; }

    /// <summary>群备注 / 指纹备忘。</summary>
    [JsonPropertyName("group_finger_memo")]
    public string? GroupFingerMemo { get; init; }
}
