using ZipperAIQQ.Channel.Failures;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// 官方错误码 → <see cref="FailureKind"/>（照 2026-12-11/12 实测清单落，不是抄文档）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么要这一层：上层只看 <see cref="FailureKind"/> 决定「要不要再叫一次模型」。
/// 把 <c>40034105</c>（主动消息未授权）错判成"瞬时故障"就会无限重试；错判成"内容问题"
/// 就会让模型去改文案 —— 两种都白烧钱（问题记录 04 #7）。
/// </para>
/// <para>
/// ⚠️ 现有 <see cref="FailureKind"/> 没有"权限"这一档，<see cref="FailureKind.RateLimited"/>
/// 也没有对应的异常类型 —— 异常侧一律折成最接近的既有类型（见 <see cref="ToException"/>），
/// 可读原因写进消息里。这条偏差是**故意的**：新增异常类型会动到上层分类器的既有口径。
/// </para>
/// </remarks>
public static class QqBotFailureMapper
{
    /// <summary>主动消息超频控。</summary>
    public const int ProactiveRateLimited = 40034100;

    /// <summary>无权限：主动消息未授权（群 / 用户没开主动推送）。</summary>
    public const int ProactiveNotAllowed = 40034105;

    /// <summary>富媒体转存失败。</summary>
    public const int MediaTransferFailed = 40034004;

    /// <summary>msg_id 已过期（被动回复窗口已过）。</summary>
    public const int MessageIdExpired = 40034005;

    /// <summary>机器人被禁言。</summary>
    public const int BotMuted = 40054002;

    /// <summary>消息被去重（相同 msg_id + msg_seq）。</summary>
    public const int DuplicateMessage = 40054005;

    /// <summary>长度超限。</summary>
    public const int ContentTooLong = 40054007;

    /// <summary>安全打击 / 内容被拒。</summary>
    public const int ContentRejected = 1100100;

    /// <summary>
    /// 判分类：**先看平台错误码，再看 HTTP 状态**。
    /// </summary>
    /// <param name="apiCode">响应体里的 <c>code</c>（没有则 <c>null</c>）。</param>
    /// <param name="httpStatus">HTTP 状态码（没有则 <c>null</c>）。</param>
    public static FailureKind Classify(int? apiCode, int? httpStatus)
    {
        if (apiCode is { } code and not 0)
        {
            return code switch
            {
                ProactiveRateLimited => FailureKind.RateLimited,

                ContentTooLong => FailureKind.ContentInvalid,
                ContentRejected => FailureKind.ContentInvalid,
                1100101 => FailureKind.ContentInvalid, // 安全打击（衍生码）
                40054010 => FailureKind.ContentInvalid, // 文档里的"不允许发送 URL"（实测未触发，仅兜底）

                ProactiveNotAllowed => FailureKind.ChannelSendFailed,
                MediaTransferFailed => FailureKind.ChannelSendFailed,
                MessageIdExpired => FailureKind.ChannelSendFailed,
                BotMuted => FailureKind.ChannelSendFailed,
                DuplicateMessage => FailureKind.ChannelSendFailed,

                // 300× 段与其它 400× 段：实测没有具体样本，按「这一条没发出去」处理（可退避重试），
                // **不猜成目标非法** —— 猜错会让上层永远不再重试这个目标。
                _ => FailureKind.ChannelSendFailed,
            };
        }

        if (httpStatus is { } status)
        {
            if (status == 429)
            {
                return FailureKind.RateLimited;
            }

            if (status == 404)
            {
                // 路由 / 对象不存在（实测"好友列表"那 6 条路径全是 404）：
                // 换目标或换接口才有意义，重发同一条没意义
                return FailureKind.TargetInvalid;
            }

            if (status is 401 or 403)
            {
                // 凭据失效 → 换 token / 查 AppSecret 才有意义，重发同一条没意义
                return FailureKind.ChannelUnavailable;
            }

            if (status >= 500)
            {
                return FailureKind.ChannelSendFailed;
            }
        }

        return FailureKind.Unknown;
    }

    /// <summary>可读原因（给模型看的那一句）。</summary>
    public static string Describe(int? apiCode, int? httpStatus, string? apiMessage)
    {
        var reason = apiCode switch
        {
            ProactiveRateLimited => "主动消息超频控（40034100）",
            ProactiveNotAllowed => "主动消息未授权：群或用户没开主动推送（40034105）",
            MediaTransferFailed => "富媒体转存失败（40034004）",
            MessageIdExpired => "msg_id 已过期：被动回复窗口已过（40034005）",
            BotMuted => "机器人在该群被禁言（40054002）",
            DuplicateMessage => "消息被去重：相同 msg_id + msg_seq 已发过（40054005）",
            ContentTooLong => "内容超长（40054007）",
            ContentRejected => "内容被平台拒绝（1100100 安全打击）",
            40054010 => "平台不允许发送该 URL（40054010）",
            null or 0 => httpStatus is { } status ? $"HTTP {status}" : "未识别的失败（无错误码）",
            _ => $"平台错误码 {apiCode}",
        };

        var detail = string.IsNullOrWhiteSpace(apiMessage) ? string.Empty : $"：{Truncate(apiMessage, 160)}";
        return reason + detail;
    }

    /// <summary>
    /// 造一个语义异常：分类器认得出类型，上层才判得对"要不要重试"。
    /// </summary>
    public static Exception ToException(string platform, int? apiCode, int? httpStatus, string? apiMessage)
    {
        var kind = Classify(apiCode, httpStatus);
        var reason = Describe(apiCode, httpStatus, apiMessage);

        return kind switch
        {
            FailureKind.ChannelUnavailable => new ChannelUnavailableException(platform, reason),
            FailureKind.TargetInvalid => new TargetInvalidException(platform, reason),
            FailureKind.ContentInvalid => new ContentInvalidException(platform, reason),

            // RateLimited / ChannelSendFailed / Unknown 都折成"这一条没发出去"
            _ => new ChannelSendFailedException(platform, reason),
        };
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
