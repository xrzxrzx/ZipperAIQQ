using System.Diagnostics;
using Microsoft.Extensions.AI;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Agent.Faces;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Agent.Reply;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Metrics;

namespace ZipperAIQQ.Agent.Tools;

/// <summary>
/// send_message 工具：AI 唯一能把话真正说出去的通道（FR-2）。
/// </summary>
/// <remarks>
/// <para>会话由平台注入，不作为工具参数 —— 否则模型会瞎填，甚至试图发到它看不到的会话。</para>
/// <para>一次调用可发多条（FR-19）；部分失败不重发已成功的，避免重试造成刷屏。</para>
/// <para>通过 onSent 回报本轮实际发出条数，上层据此决定是否兜底发送（FR-2.1）。</para>
/// </remarks>
public static class SendMessageTool
{
    public const string ToolName = "send_message";

    /// <summary>本次调用只含沉默信号时的工具返回（不是失败，只是没东西可发）。</summary>
    private const string SilenceHandledNote = "定时任务已按沉默处理：SKIP 是给程序的信号，不会发给对方。";

    public static AIFunction Create(
        IMessageChannel channel,
        IMessageStore store,
        string botUserId,
        ChatRef chat,
        int maxMessages,
        Func<CancellationToken, Task> waitInterval,
        FaceCatalog faces,
        IMetricsStore metrics,
        Action<int> onSent,
        Action<FailureKind>? onFailure = null,
        ReplyLengthBudget? budget = null,
        Func<string, int, CancellationToken, Task<string>>? condense = null,
        Func<string, CancellationToken, Task<string>>? hygiene = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(waitInterval);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(onSent);

        // R-11 / J-2：条数取「全局上限」与「本轮预算」的较小值
        var cap = Math.Max(1, budget is null ? maxMessages : Math.Min(maxMessages, budget.MaxMessages));

        // 平台能力（BUG-4 / BUG-9）：qqbot 与 douyin 都**没有**发表情的实现。
        // 在它们上面教模型写 [表情:名字]，等于教它写一串会被当话发出去的方括号。
        // 判据只看**本会话所在平台**（复合通道的 Capabilities 是并集，用它会误判）。
        var hasFace = channel.CapabilitiesFor(chat.Platform).HasFlag(ChannelCapabilities.Face);

        return AIFunctionFactory.Create(
            async (string[] messages, CancellationToken ct) =>
            {
                var requested = (messages ?? [])
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Take(cap)
                    .ToArray();

                // 定时任务的沉默哨兵（BUG-10）：SKIP 是**给程序的信号**，不是要发的话。
                // 模型偶尔会把它当正文塞进 send_message（生产库里就有正文为 SKIP 的走出消息），
                // 这里连同降级代发路径一起拦掉。**只在定时任务作用域内**生效 ——
                // 普通聊天里主人真的只说一句 SKIP，那是要发的内容，必须照发。
                var silenced = ScheduleExecutionScope.IsActive
                    ? requested.Where(m => ReplySilence.IsSilence(m)).ToArray()
                    : [];

                var toSend = ScheduleExecutionScope.IsActive
                    ? requested.Where(m => !ReplySilence.IsSilence(m)).ToArray()
                    : requested;

                if (toSend.Length == 0)
                {
                    // 一条都没剩：全是沉默信号时明确告诉模型"已经按沉默处理"，
                    // 否则它会以为发失败了，换个说法再发一遍。
                    return silenced.Length > 0
                        ? SilenceHandledNote
                        : "没有可发送的内容。";
                }

                var sent = 0;
                // 解析后一个段都不剩的条数（只含表外表情名/表情标记）。
                // **不是失败**：通道没坏，是这条内容本身发不出去，回给模型的建议也完全不同。
                var emptyCount = 0;
                var failures = new List<(FailureKind Kind, string Message)>();

                using var toolActivity = AgentTelemetry.Source.StartActivity("tool.send_message");
                toolActivity?.SetTag("message.count", toSend.Length);
                toolActivity?.SetTag("throttle.scope", "session");

                var sw = Stopwatch.StartNew();

                foreach (var text in toSend)
                {
                    var finalText = text;

                    // J-2：超预算先让模型重写（拍板），改写后仍超长才本地裁到完整句
                    if (budget is not null && finalText.Length > budget.MaxChars)
                    {
                        var rewritten = condense is null
                            ? finalText
                            : await condense(finalText, budget.MaxChars, ct).ConfigureAwait(false);
                        finalText = ReplyLengthPolicy.TrimToBudget(rewritten, budget.MaxChars);
                        await RecordMetricsAsync(metrics, chat.SessionId, "reply.trimmed").ConfigureAwait(false);
                    }

                    // B6：免拒绝校准 —— 只扫**最终文本**，不扫工具返回、不扫错误信息
                    if (hygiene is not null)
                    {
                        finalText = await hygiene(finalText, ct).ConfigureAwait(false);

                        // 纠正后的文本仍要守预算：这里只做本地句末裁剪，不再调模型
                        // （再调一次既费钱，也容易把刚换好的说法重新切碎）
                        if (budget is not null && finalText.Length > budget.MaxChars)
                        {
                            finalText = ReplyLengthPolicy.TrimToBudget(finalText, budget.MaxChars);
                        }
                    }

                    // 先解析、再排队：解析结果为空就没什么可发的，
                    // 没必要为一条发不出去的消息白等一个会话间隔。
                    var segments = MessageContentParser.Parse(finalText, faces);

                    if (segments.Count == 0)
                    {
                        // 只含表外表情名 / 表情标记：标记被丢弃后一个段都不剩（BUG-9）。
                        // 这里**不调 SendAsync** —— 发出去只会是字面量，或者一条空消息。
                        emptyCount++;
                        continue;
                    }

                    // 会话级最小间隔：**每次真正发送前**都排一次队。
                    // （以前是 `if (sent > 0)` —— 单条发送、跨轮次完全不等，等于没限速）
                    await waitInterval(ct).ConfigureAwait(false);

                    var outgoing = new OutgoingMessage
                    {
                        Chat = chat,
                        Segments = segments,
                    };

                    try
                    {
                        await channel.SendAsync(outgoing, ct).ConfigureAwait(false);
                        sent++;

                        // 发出的也要落库（FR-20.3：聊天记录要能看到 AI 说了什么）
                        // 落库失败不影响「已经发出去」这个事实，所以单独 try
                        try
                        {
                            await store.AppendOutgoingAsync(outgoing, botUserId, BeijingTime.Now, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            // 只记不抛：消息已经发出去了，落库失败不该让工具报错
                            _ = ex;
                        }
                    }
                    catch (Exception ex)
                    {
                        // 把「为什么失败」报给上层：Agent 靠它决定要不要再问模型（问题记录 04 #7）。
                        var kind = SendFailureClassifier.Classify(ex);
                        onFailure?.Invoke(kind);
                        failures.Add((kind, ex.Message));
                    }
                }

                sw.Stop();
                await RecordMetricsAsync(metrics, chat.SessionId, "tool.send_message", sw.Elapsed.TotalMilliseconds).ConfigureAwait(false);

                if (sent > 0)
                {
                    onSent(sent);
                }

                // 跳过的要说清「为什么 + 下一步」，否则模型只会原样重发一遍。
                var skippedNote = emptyCount == 0
                    ? string.Empty
                    : hasFace
                        ? $"有 {emptyCount} 条只含表外表情名，已跳过：{ToolPlatforms.DisplayName(chat.Platform)} 的表情表里查不到这些名字，"
                          + "请改用文字或直接写 emoji 字符（如 😂）。"
                        : $"有 {emptyCount} 条只含表外表情名/表情标记，已跳过：{ToolPlatforms.DisplayName(chat.Platform)} 发不了系统表情，"
                          + "请改说文字或直接写 emoji 字符（如 😂）。";

                if (sent == 0 && failures.Count == 0 && emptyCount > 0)
                {
                    // 一条都没发出去，且原因全是表情查不到。
                    // 没有 Face 能力的平台再补一句"为什么连近似都发不了"，免得它换个表外名字接着试。
                    var platformHint = hasFace
                        ? string.Empty
                        : $"而且{ToolPlatforms.DisplayName(chat.Platform)} 发不了系统表情，";
                    return "这条消息里的表情名都不在表情表里（发出去只会变成字面量），"
                           + platformHint
                           + "请改用文字或直接写 emoji 字符。";
                }

                if (failures.Count == 0)
                {
                    // 发成功 ≠ 原样发出：抖音的引用 / @ 会降级（ack.degraded）。
                    // 不说这一句，模型就会以为「@ 到了」「引用上了」，下一轮还会问"对方怎么没反应"。
                    var sink = channel as ISendNoticeSink;
                    var degraded = sink?.TakeLastDegraded(chat.Platform, chat.SessionId);
                    var delivery = sink?.TakeLastDelivery(chat.Platform, chat.SessionId);

                    var summary = string.IsNullOrWhiteSpace(delivery)
                        ? $"已发送 {sent} 条消息。"
                        : $"已发送 {sent} 条消息（{delivery}）。";

                    if (!string.IsNullOrWhiteSpace(degraded))
                    {
                        summary += $"注意：部分内容未能原样发出（降级：{degraded}），"
                                   + "对方看到的是降级后的版本（例如引用变成了普通消息、@ 没有生效）。";
                    }

                    if (skippedNote.Length > 0)
                    {
                        summary += " " + skippedNote;
                    }

                    // 沉默信号与正常内容混在一次调用里：只发正常内容，哨兵静默跳过（但要说明，免得模型以为漏了）
                    return silenced.Length == 0
                        ? summary
                        : summary + $"（已跳过 {silenced.Length} 条沉默信号：SKIP 是给程序的信号，不是要发的话。）";
                }

                // 回给模型的不只是原因，还有「下一步该怎么办」—— 否则它只会换个说法重发。
                var details = string.Join("；", failures.Select(f => f.Message));
                var guidance = string.Join(
                    " ",
                    failures.Select(f => f.Kind).Distinct().Select(FailureGuidance.Describe));

                var failureReport = $"已发送 {sent} 条；{failures.Count} 条失败：{details}。{guidance}";
                if (skippedNote.Length > 0)
                {
                    failureReport += " " + skippedNote;
                }

                return silenced.Length == 0
                    ? failureReport
                    : failureReport + $"（另跳过 {silenced.Length} 条沉默信号：SKIP 是给程序的信号，不是要发的话。）";
            },
            name: ToolName,
            description:
                "向**当前会话**发送消息。只有调用这个工具，你说的话才会真正发出去。" +
                $"可以一次发送多条（最多 {cap} 条），用于模拟真人把一句话分几条发。" +
                "不需要也不能指定发给谁 —— 会话是固定的。" +
                (hasFace
                    ? "发图片和发文字**用同一个工具**：先 list_faces 查到名字，再把 [表情:名字] 写进消息里即可"
                      + "（单独一条只写 [表情:名字] 会作为大图发出）。图片的实际发送方式由通道自行处理，你不用管。"
                    : "⚠️ 本平台**没有**系统表情能力：**不要**写 [表情:名字] —— 写了也不会变成表情，"
                      + "只会变成一串方括号，或者干脆发不出去。想表达情绪就直接写 emoji 字符（😂🥲）或文字。"
                      + "发图片仍用这个工具，实际发送方式由通道自行处理，你不用管。"));
    }

    /// <summary>
    /// 记录一次工具调用的耗时。
    /// </summary>
    /// <remarks>
    /// 一次调用可能发多条消息，所以按**调用**记一行：
    /// 按条记会让表迅速膨胀，而「工具调用慢在哪」本来就该按调用看。
    /// 指标失败不影响发送结果 —— 消息已经发出去了。
    /// </remarks>
    private static async Task RecordMetricsAsync(
        IMetricsStore metrics, string sessionId, string kind, double elapsedMs = 0)
    {
        try
        {
            await metrics
                .RecordAsync(new MetricEntry(sessionId, kind, elapsedMs, null, null))
                .ConfigureAwait(false);
        }
        catch
        {
            // 指标是观测，不是功能；失败不上抛
        }
    }
}
