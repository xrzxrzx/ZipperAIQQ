using Serilog;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Douyin;

namespace ZipperAIQQ.Server.Channels;

public sealed partial class DouyinChannel
{
    // ─────────────────────────── IDouyinCommentSource（B5 评论区） ───────────────────────────

    /// <inheritdoc />
    bool Douyin.IDouyinCommentSource.IsReady =>
        !_disposed && _connection is not null && _options.Enabled;

    /// <inheritdoc />
    string Douyin.IDouyinCommentSource.NotReadyReason
    {
        get
        {
            if (_disposed)
            {
                return "抖音通道已释放。";
            }

            if (!_options.Enabled)
            {
                return "抖音接入已停用（客户端「第三方平台接入」里可以打开）。";
            }

            return _connection is null
                ? "抖音未连接：浏览器底座还没连上 /ws/channel（评论工具暂时不可用）。"
                : string.Empty;
        }
    }

    /// <inheritdoc />
    async Task<Douyin.DouyinCommentList> Douyin.IDouyinCommentSource.ListAsync(
        string itemId, int maxPages, int maxComments, int timeoutMs, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["itemId"] = itemId,
            ["maxPages"] = Math.Max(1, maxPages),
            ["maxComments"] = Math.Max(1, maxComments),
            ["timeoutMs"] = Math.Max(1_000, timeoutMs),
        };

        // 与媒体请求同口径：sidecar 的 timeout 管它自己的动作，服务端多等一段宽限，
        // 否则服务端先超时、sidecar 随后回来的 result 落进「无人等待」被丢掉（白翻一遍评论区）
        var result = await QueryAsync(
                DouyinFrameTypes.CommentList, "评论列表", payload, timeoutMs + MediaGraceMs, ct)
            .ConfigureAwait(false);

        var list = DouyinProtocol.ParseCommentList(result.Data)
                   ?? throw new InvalidOperationException(
                       "抖音评论响应解析失败（sidecar 没回 itemId）。");

        _logger.Debug(
            "抖音读评论完成：id={ItemId} 条数={Count} 页数={Pages} 截断={Truncated}",
            itemId, list.Comments.Count, list.Pages, list.Truncated);

        return list;
    }

    /// <inheritdoc />
    async Task<Douyin.DouyinCommentReplyResult> Douyin.IDouyinCommentSource.ReplyAsync(
        Douyin.DouyinCommentReplyRequest request, int timeoutMs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ItemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Text);

        // sidecar 按这个时限给自己设截止时间：超时前没提交就必须放弃，别在服务端记了超时之后又真发出去（会造成重复）。
        var payload = request.ToPayload();
        payload["timeoutMs"] = Math.Max(1_000, timeoutMs);

        var result = await QueryAsync(
                DouyinFrameTypes.CommentReply, "回评论", payload, timeoutMs + MediaGraceMs, ct, allowFailure: true)
            .ConfigureAwait(false);

        if (!result.Ok)
        {
            // sidecar 的 ok:false 必定发生在提交边界之前（提交后未知会返回 ok:true, uncertain:true）。
            throw new DouyinCommentReplyRejectedException(result.Error ?? "sidecar 明确拒绝，未提交评论。");
        }

        var reply = DouyinProtocol.ParseCommentReply(result.Data)
                    ?? throw new InvalidOperationException(
                        "抖音回评论的响应解析失败（sidecar 没回 itemId）。");

        _logger.Information(
            "抖音回评论完成：id={ItemId} 干跑={DryRun} 定位={MatchedBy} 回读={Readback}",
            request.ItemId, reply.DryRun, reply.MatchedBy ?? "-", reply.Readback);

        return reply;
    }


    // ─────────────────────────── 评论通知（BUG-07） ───────────────────────────

    /// <summary>
    /// 入站类帧的共用闸门（握手未确认 / 接入停用 ⇒ 丢弃）。
    /// </summary>
    /// <param name="label">日志里怎么叫这类帧（「入站」/「评论通知」）。</param>
    /// <remarks>
    /// 抽出来是因为 BUG-07 又加了一条入站路径：闸门抄两遍，迟早只改一边 ——
    /// 而漏掉的这一边意味着"冒名的 sidecar 抢在 hello 之前发一帧就能进模型"（审查 N-6）。
    /// </remarks>
    private bool IsInboundEventAllowed(string label)
    {
        if (_driver is null)
        {
            _logger.Debug("丢弃未完成握手的连接发来的{Label}帧（driver 未确认）", label);
            return false;
        }

        if (!_options.Enabled)
        {
            _logger.Debug("抖音接入已停用，丢弃{Label}帧", label);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 评论通知 → 平台无关的通知事件（发到既有通知通道）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 会话用「评论者 ↔ 我的私聊」，因为 <see cref="ChatRef"/> 没有"评论区"这种类型：
    /// 通知的落库 / 开关 / 前端展示都按会话走，挂在私聊上至少能说清"是谁"。
    /// </para>
    /// <para>
    /// <see cref="IncomingNotice.Extra"/> 里带 <c>itemId</c> / <c>commentId</c>：
    /// 这两个 id 是唯一能回到那条评论的抓手，丢掉它们通知就只是个"有人提到了你"的哑提示。
    /// </para>
    /// </remarks>
    private IncomingNotice CreateCommentNotice(DouyinCommentNotice notice)
    {
        var actor = new SenderInfo
        {
            UserId = notice.FromUid ?? UnknownUser,
            Nickname = notice.FromNickname,
            // 评论区来的人不一定是好友：**不猜**（埋点用 IsFriend 的地方会看到 false）
            IsFriend = false,
        };

        return new IncomingNotice
        {
            Chat = new ChatRef
            {
                Platform = PlatformName,
                Type = ChatType.Private,
                Id = notice.FromUid ?? UnknownUser,
            },
            // 平台没给通知时间（帧里只有 content 与 id）：如实取当前时间，别假装是平台时间戳
            OccurredAt = DateTimeOffset.UtcNow,
            EventId = $"comment-notice:{notice.CommentId}",
            Type = NoticeType.DouyinCommentMention,
            RawType = DouyinFrameTypes.CommentNotice,
            Actor = actor,
            RelatedMessageId = notice.CommentId,
            Extra = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = notice.Kind,
                ["itemId"] = notice.ItemId,
                ["commentId"] = notice.CommentId,
                ["text"] = notice.Text,
                ["noticeId"] = notice.NoticeId ?? string.Empty,
            },
        };
    }

    /// <summary>
    /// 评论通知 → 一条「入站消息」（投给 Agent，让它用 <c>douyin_comment_reply</c> 去回）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么走消息而不是自己发：模型需要 <c>itemId</c> 才能调工具，而工具的参数只能从上下文拿。
    /// 把 id 写进正文是唯一不需要动 <see cref="IncomingMessage"/> 契约的办法
    /// （与 sidecar 的 <c>[视频 id=…]</c> 同一思路）。
    /// </para>
    /// <para>
    /// <see cref="InboundEvent.EventId"/> 用评论 id 派生：同一条评论重复到达时靠 Messages 的唯一索引兜住，
    /// 不会让模型对同一条评论回两次。
    /// </para>
    /// </remarks>
    private IncomingMessage CreateCommentMentionMessage(DouyinCommentNotice notice)
    {
        var action = notice.Kind switch
        {
            "at" => "在评论里 @ 了你",
            "comment" => "评论了你",
            _ => "在评论区提到了你",
        };

        var text =
            $"[抖音评论] 有人{action}（作品 id={notice.ItemId}，评论 id={notice.CommentId}，"
            + $"来自 {notice.FromNickname ?? "某人"}（{notice.FromUid ?? UnknownUser}））：{notice.Text}";

        return new IncomingMessage
        {
            Chat = new ChatRef
            {
                Platform = PlatformName,
                Type = ChatType.Private,
                Id = notice.FromUid ?? UnknownUser,
            },
            OccurredAt = DateTimeOffset.UtcNow,
            EventId = $"comment-notice:{notice.CommentId}",
            Sender = new SenderInfo
            {
                UserId = notice.FromUid ?? UnknownUser,
                Nickname = notice.FromNickname,
                IsFriend = false,
            },
            Segments = [new TextSegment(text)],
        };
    }

    /// <summary>日志用截断（正文不进日志全文：那是别人写的话）。</summary>
    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max] + "…";
    }
}
