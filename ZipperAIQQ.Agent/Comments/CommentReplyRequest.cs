namespace ZipperAIQQ.Agent.Comments;

/// <summary>
/// 回一条抖音评论（B5）。
/// </summary>
/// <remarks>
/// 写回复必须提供评论 id；作者 + 内容片段只用于阅读时辨认，不能用于无 id 写定位。
/// <see cref="DryRun"/> 是给模型与验收用的「只填入不发」：它会真的点开回复、输入并校验
/// <c>@</c> 前缀，但**不提交**，所以对外零副作用。
/// </remarks>
/// <param name="ItemId">作品 id。</param>
/// <param name="Text">要回复的正文。</param>
/// <param name="CommentId">评论 id（可空）。</param>
/// <param name="Author">评论作者昵称（可空）。</param>
/// <param name="TextMatch">评论内容片段（可空）。</param>
/// <param name="DryRun">只填入不提交。</param>
public sealed record CommentReplyRequest(
    string ItemId,
    string Text,
    string? CommentId = null,
    string? Author = null,
    string? TextMatch = null,
    bool DryRun = false)
{
    /// <summary>是否给了评论 id（没有 id 就在动手前拒绝，不再宣称可写定位）。</summary>
    public bool HasLocator =>
        !string.IsNullOrWhiteSpace(CommentId);
}
