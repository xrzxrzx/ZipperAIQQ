using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Server.Orchestration;

/// <summary>
/// 把「一批合并消息」的段拼成**交给 Agent 的那一份**（BUG-02：抖音 / QQ 通道读不到图片）。
/// </summary>
/// <remarks>
/// <para>
/// **为什么不能只取最后一条的段**：连发合并（debounce 窗口）会把「先发图、再发一句话」
/// 并成一批，而图片 / 语音这类媒体段**只活在自己那条消息里**。只把 <c>batch[^1].Segments</c>
/// 交给 Agent，图片段就在 <c>AgentRunRequest.Segments</c> 里彻底消失 ——
/// <c>ChatAgent</c> 的 <c>hasImage</c> 与视觉投喂都看这一份，
/// 于是图片永远不会被喂给视觉模型，用户看到的就是「读不到图片」。
/// </para>
/// <para>
/// **为什么不是「全批段直接拼接」**：<c>ChatAgent.BuildUserMessageAsync</c> 在多模态分支里
/// 会把 <c>request.Segments</c> 的**每一种段**都塞进模型消息（文本 / 表情 / 语音 / @ 都算），
/// 全批拼接就等于把前面几条的文本再搬一遍进这一轮；而批内文本本来已由
/// <c>ChatAgent.RenderContent</c> 按 <c>Request.Batch</c> 逐行渲染过。
/// 所以这里只补齐**媒体**：批内所有媒体段（图片 / 语音）+ 最后一条的其余段（保持批内顺序）。
/// </para>
/// <para>
/// <c>Sender</c> / <c>UserText</c> / <c>Now</c> 仍取最后一条（「这一轮是谁在说话」），
/// 与本函数无关 —— 本函数只管段。
/// </para>
/// </remarks>
public static class BatchSegments
{
    /// <summary>
    /// 合并一批消息的段：**批内全部媒体段（<see cref="ImageSegment"/> / <see cref="RecordSegment"/>）
    /// + 最后一条的其余段**（保持顺序）。
    /// </summary>
    /// <param name="batch">按到达顺序排列的一批消息。</param>
    /// <returns>
    /// 交给 <c>AgentRunRequest.Segments</c> 的段列表（只读）；空批返回空列表。
    /// </returns>
    /// <remarks>
    /// 单条消息时结果与那条消息的段等价 —— 合并不得改变原有的单条行为。
    /// </remarks>
    public static IReadOnlyList<MessageSegment> Merge(IReadOnlyList<IncomingMessage> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (batch.Count == 0)
        {
            return [];
        }

        var lastIndex = batch.Count - 1;
        var merged = new List<MessageSegment>();

        for (var index = 0; index < batch.Count; index++)
        {
            var isLast = index == lastIndex;

            foreach (var segment in batch[index].Segments)
            {
                // 媒体段一律收（图片 / 语音只在自己那条消息里，丢了就再也补不回来）；
                // 其余段只收最后一条的（见类型注释：多模态分支会把所有段喂给模型，重复的文本没有价值）。
                if (isLast || IsMedia(segment))
                {
                    merged.Add(segment);
                }
            }
        }

        return merged;
    }

    /// <summary>
    /// 这条段是不是「只活在自己那条消息里、不能随批合并丢掉」的媒体。
    /// </summary>
    /// <remarks>
    /// 判据是「<c>ChatAgent</c> 会为它单独投喂内容」：图片走视觉输入，语音走转写文本。
    /// 别把 <c>TextSegment</c> 算进来 —— 批内文本已经由 <c>RenderContent</c> 逐行渲染过了。
    /// </remarks>
    private static bool IsMedia(MessageSegment segment) =>
        segment is ImageSegment or RecordSegment;
}
