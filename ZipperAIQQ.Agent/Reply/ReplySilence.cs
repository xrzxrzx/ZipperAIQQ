namespace ZipperAIQQ.Agent.Reply;

/// <summary>
/// 沉默哨兵：模型用「只说 <c>SKIP</c>」表达"这一轮没必要发消息"（BUG-10）。
/// </summary>
/// <remarks>
/// <para>
/// <c>SKIP</c> 是**给程序的信号**，不是要发出去的话。定时任务的提示词就是这么教模型的，
/// 但它只是一个自然语言约定 —— 没有这道判据，模型会在漂移重试、降级代发、工具调用里
/// 把哨兵当正文发出去（实测：生产库里有正文为 <c>SKIP</c> 的走出消息）。
/// </para>
/// <para>
/// 判据刻意**收紧**：只有"整段就是哨兵"才算（可带一个结尾句点），
/// 「SKIP 一下这个话题吧」这种正常句子必须照发 —— 误吞正常内容比漏吞哨兵严重得多。
/// </para>
/// <para>
/// 生效范围由调用方把关：只有定时任务作用域（<see cref="ZipperAIQQ.Agent.Cost.ScheduleExecutionScope.IsActive"/>）
/// 内才拦。普通聊天里主人真的只回一句 SKIP，那是他说的话，不该被吞。
/// </para>
/// </remarks>
public static class ReplySilence
{
    /// <summary>哨兵词本身。</summary>
    public const string Sentinel = "SKIP";

    /// <summary>
    /// 判据的长度上限（含结尾句点）。超过它直接判"不是哨兵"，
    /// 免得把一个以 SKIP 开头的正常句子误当成沉默信号。
    /// </summary>
    private const int MaxSentinelLength = 8;

    /// <summary>
    /// 这段文本是不是沉默哨兵（<c>SKIP</c> / <c>skip</c> / <c>SKIP.</c> / <c>skip。</c>）。
    /// </summary>
    /// <remarks>
    /// 比较用 <see cref="StringComparison.OrdinalIgnoreCase"/>：<c>ToUpper()</c> 再去比会踩
    /// 土耳其语等区域性的 <c>i</c> 折叠坑，且每次都要分配一个新串。
    /// </remarks>
    public static bool IsSilence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.Length > MaxSentinelLength)
        {
            return false;
        }

        // 允许模型给它配一个句点：「SKIP.」「skip。」
        if (trimmed.EndsWith('.') || trimmed.EndsWith('。'))
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        return string.Equals(trimmed, Sentinel, StringComparison.OrdinalIgnoreCase);
    }
}
