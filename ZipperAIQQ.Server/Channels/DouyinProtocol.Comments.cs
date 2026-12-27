using System.Text.Json.Nodes;
using ZipperAIQQ.Server.Douyin;

namespace ZipperAIQQ.Server.Channels;

public static partial class DouyinProtocol
{
    // ─────────────────────────── 解析：评论结果（B5） ───────────────────────────

    /// <summary>解析 <c>comment.list</c> 的结果；缺 <c>itemId</c> 返回 <c>null</c>。</summary>
    /// <param name="data"><c>result</c> 帧的 data。</param>
    /// <remarks>
    /// 单条评语解析不出来**只跳过那一条**（不整包失败）：评论区里混进一条结构异常的块
    /// 不该让「读评论」整个变成「读不到」，否则模型只会重试到超时。
    /// </remarks>
    public static DouyinCommentList? ParseCommentList(JsonObject? data)
    {
        if (data is null)
        {
            return null;
        }

        var itemId = GetNonEmpty(data, "itemId");
        if (itemId is null)
        {
            return null;
        }

        var comments = new List<DouyinCommentItem>();
        if (data["comments"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (ParseCommentItem(node) is { } comment)
                {
                    comments.Add(comment);
                }
            }
        }

        var pages = GetInt(data, "pages") ?? 1;

        return new DouyinCommentList(
            ItemId: itemId,
            Comments: comments,
            Pages: Math.Max(1, pages),
            Truncated: GetBool(data, "truncated") ?? false,
            Note: GetNonEmpty(data, "note"));
    }

    /// <summary>解析 <c>comment.reply</c> 的结果；缺 <c>itemId</c> 返回 <c>null</c>。</summary>
    /// <param name="data"><c>result</c> 帧的 data。</param>
    public static DouyinCommentReplyResult? ParseCommentReply(JsonObject? data)
    {
        if (data is null)
        {
            return null;
        }

        var itemId = GetNonEmpty(data, "itemId");
        if (itemId is null)
        {
            return null;
        }

        return new DouyinCommentReplyResult(
            ItemId: itemId,
            DryRun: GetBool(data, "dryRun") ?? false,
            MatchedBy: GetNonEmpty(data, "matchedBy"),
            Readback: GetBool(data, "readback") ?? false,
            Note: GetNonEmpty(data, "note"),
            Uncertain: GetBool(data, "uncertain") ?? false);
    }

    /// <summary>
    /// 解析 <c>comment.notice</c> 帧体（BUG-07）；缺 <c>commentId</c> 或缺 <c>itemId</c> 返回 <c>null</c>。
    /// </summary>
    /// <param name="data">帧体。</param>
    /// <remarks>
    /// 与 <see cref="ParseCommentList"/> 同口径：**缺 id 就是不可用** ——
    /// 回不了评论（定位不到那一条）、也读不了评论区（不知道哪条作品），
    /// 留着只会让上层拿着一串没用的字段去猜。正文允许为空（空评论确实存在）。
    /// </remarks>
    public static DouyinCommentNotice? ParseCommentNotice(JsonObject? data)
    {
        if (data is null)
        {
            return null;
        }

        var commentId = GetNonEmpty(data, "commentId");
        var itemId = GetNonEmpty(data, "itemId");
        if (commentId is null || itemId is null)
        {
            return null;
        }

        return new DouyinCommentNotice(
            CommentId: commentId,
            ItemId: itemId,
            Kind: GetNonEmpty(data, "kind") ?? "other",
            Text: GetNonEmpty(data, "text") ?? string.Empty,
            FromUid: GetNonEmpty(data, "fromUid"),
            FromNickname: GetNonEmpty(data, "fromNickname"),
            NoticeId: GetNonEmpty(data, "noticeId"));
    }

    /// <summary>解析评论数组里的一条；缺正文返回 <c>null</c>（正文是唯一不可省的字段）。</summary>
    private static DouyinCommentItem? ParseCommentItem(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return null;
        }

        var text = GetNonEmpty(obj, "text");
        if (text is null)
        {
            return null;
        }

        return new DouyinCommentItem(
            Id: GetNonEmpty(obj, "id"),
            Author: GetNonEmpty(obj, "author") ?? "unknown",
            AuthorId: GetNonEmpty(obj, "authorId"),
            Text: text,
            Time: GetNonEmpty(obj, "time"),
            Likes: GetInt(obj, "likes"),
            ReplyCount: GetInt(obj, "replyCount"),
            Pinned: GetBool(obj, "pinned") ?? false,
            Mentions: ParseStringArray(obj["mentions"]));
    }

    /// <summary>把 JSON 数组读成字符串列表（非字符串 / 空白一律丢弃）。</summary>
    private static IReadOnlyList<string> ParseStringArray(JsonNode? node)
    {
        if (node is not JsonArray array)
        {
            return [];
        }

        var values = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text)
                && !string.IsNullOrWhiteSpace(text))
            {
                values.Add(text);
            }
        }

        return values;
    }
}
