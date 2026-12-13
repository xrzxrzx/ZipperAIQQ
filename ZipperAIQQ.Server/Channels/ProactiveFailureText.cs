using System.Globalization;
using ZipperAIQQ.Channel.QqBot;

namespace ZipperAIQQ.Server.Channels;

/// <summary>
/// 官方平台的主动消息错误码 → **人话**（B4 要求 2）。
/// </summary>
/// <remarks>
/// <para>
/// 通道层（B1，已定稿）把码值写进了可读原因，例如 <c>主动消息未授权：群或用户没开主动推送（40034105）</c>；
/// 但那句话是"给开发看的四不像"：既有中文解释又有码。这里做的事是**换成一句能直接展示的话**，
/// 码值只留在日志里（<c>_logger.Warning(ex, …)</c> 打的就是原异常）。
/// </para>
/// <para>
/// 识别方式是**消息里的码值子串**（<see cref="QqBotFailureMapper"/> 的公开常量，不另写字面量）。
/// 为什么不用 <c>FailureKind</c>：<c>40034105</c> 折成了 <c>ChannelSendFailed</c>，与"这一条没发出去"
/// 共用一档，从类型上分不出"没权限"；而 <see cref="ZipperAIQQ.Channel.Failures.FailureKind.RateLimited"/>
/// 也覆盖普通 429。通道侧已经定稿只读，所以在 Server 侧按码值兜一层是唯一不越界的地方。
/// </para>
/// </remarks>
public static class ProactiveFailureText
{
    /// <summary>无权限：群 / 用户没开主动推送（<c>40034105</c>）。</summary>
    public static bool IsDenied(Exception exception) =>
        Contains(exception, QqBotFailureMapper.ProactiveNotAllowed);

    /// <summary>超频控（<c>40034100</c>）。</summary>
    public static bool IsRateLimited(Exception exception) =>
        Contains(exception, QqBotFailureMapper.ProactiveRateLimited);

    /// <summary>
    /// 这一类失败**不要重试**（Q-4 已定）。
    /// </summary>
    /// <remarks>
    /// 无权限 → 重试一百次还是没权限；超频控 → 延后重试就是"过一会儿莫名冒一句"，正是 Q-4 明确否掉的。
    /// </remarks>
    public static bool IsUnretryable(Exception exception) =>
        IsDenied(exception) || IsRateLimited(exception);

    /// <summary>把异常翻成一句给人看的原因（**不含原始码**）。</summary>
    public static string Explain(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (IsDenied(exception))
        {
            return "该会话未允许主动消息（群主或用户没开「主动推送」开关），本次没有发送；"
                + "在机器人资料页开启后再试";
        }

        if (IsRateLimited(exception))
        {
            return "主动消息超出频率限制，稍后再试";
        }

        // 其它失败原样透出：换文案只会让真正的原因更难查
        return exception.Message;
    }

    /// <summary>预检失败时塞进原因里的**一行摘要**（去换行 + 截断）。</summary>
    public static string Brief(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var text = exception.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            text = exception.GetType().Name;
        }

        return text.Length <= 120 ? text : string.Concat(text.AsSpan(0, 120), "…");
    }

    /// <summary>
    /// 异常自身（含内层）的文案里是否出现该码值。
    /// </summary>
    /// <remarks>
    /// 只看消息文本：<c>40034105</c> 这类码值由平台返回，本仓库只把它拼进了异常消息
    /// （<see cref="QqBotFailureMapper.Describe"/>），没有别的载体可用。
    /// </remarks>
    private static bool Contains(Exception exception, int code)
    {
        var needle = code.ToString(CultureInfo.InvariantCulture);

        var current = exception;
        for (var depth = 0; current is not null && depth < 4; depth++)
        {
            if (current.Message.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }
}
