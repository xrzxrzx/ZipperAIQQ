using Microsoft.Extensions.AI;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Storage.Messages;

namespace ZipperAIQQ.Agent;

public sealed partial class ChatAgent
{
    /// <summary>
    /// 从库里恢复热窗历史（**实例存活期内只做一次**）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 重启后 <c>_history</c> 是空的，只靠摘要 + 检索，模型会把「最开始说过什么」
    /// 答成旧摘要。这就是「会话从库恢复」：照着最近 N 条把对话接上。
    /// </para>
    /// <para>
    /// ⚠️ 本轮这批消息**已经落库**（路由是先存再调），必须按 <c>EventId</c> 排除，
    /// 否则同一条消息会在「恢复的历史」和「本轮 userLine」里各出现一次。
    /// </para>
    /// </remarks>
    private Task EnsureHistoryLoadedAsync(AgentRunRequest request, CancellationToken ct)
    {
        return _historyLoadTask ??= LoadHistoryAsync(request, ct);
    }

    private async Task LoadHistoryAsync(AgentRunRequest request, CancellationToken ct)
    {
        try
        {
            var currentIds = request.Batch
                .Select(m => m.EventId)
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.Ordinal);

            // 多取批内条数，保证排除掉本批之后仍能凑满热窗
            var recent = await _store
                .GetRecentAsync(SessionId, _options.HotWindowMessages + Math.Max(1, request.Batch.Count), ct)
                .ConfigureAwait(false);

            var added = 0;
            foreach (var stored in recent)
            {
                if (stored.Message.EventId is { Length: > 0 } id && currentIds.Contains(id))
                {
                    continue;
                }

                _history.Add(ToHistoryMessage(stored));
                added++;
            }

            TrimHistory();

            if (added > 0)
            {
                _logger.Information("会话 {SessionId} 从库恢复历史 {Count} 条", SessionId, _history.Count);
            }
        }
        catch (Exception ex)
        {
            // 恢复失败就当没有历史：不能因为读库失败把对话卡死
            _logger.Warning(ex, "会话 {SessionId} 历史恢复失败，本轮从空历史开始", SessionId);
        }
    }

    /// <summary>把入库消息还原成给模型看的历史条目（格式与实时消息保持一致）。</summary>
    private static ChatMessage ToHistoryMessage(StoredMessage stored)
    {
        // 命令响应单独标注：它**不是 AI 说的话**（FR-9.4），
        // 不标注的话模型会把「/status 的输出」当成自己之前的发言。
        if (stored.IsCommand)
        {
            return new ChatMessage(ChatRole.User, $"[命令结果] {stored.Message.PlainText}");
        }

        var text =
            $"[{BeijingTime.Format(stored.Message.OccurredAt)}] {stored.Message.Sender.DisplayName}：{stored.Message.PlainText}";

        return new ChatMessage(stored.IsOutgoing ? ChatRole.Assistant : ChatRole.User, text);
    }

    /// <summary>热窗裁剪（M1-C 会换成真正的三层策略）。</summary>
    private void TrimHistory()
    {
        var max = Math.Max(2, _options.HotWindowMessages);
        if (_history.Count > max)
        {
            _history.RemoveRange(0, _history.Count - max);
        }
        }
}
