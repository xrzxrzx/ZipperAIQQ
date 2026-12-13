namespace ZipperAIQQ.Channel.QqBot.Dto;

/// <summary>
/// 发消息 / 上传的响应（<c>{id, timestamp, ext_info:{ref_idx}}</c>）。
/// </summary>
/// <remarks>
/// <c>ref_idx</c> 是**自己发的这条消息**的引用锚点：以后它被引用时要带上它，
/// 而不是 <see cref="Id"/>（消息 id 与引用 id 是两套东西，混用会静默不显示引用）。
/// </remarks>
public sealed record QqBotSendResponse
{
    /// <summary>消息 id（也用于去重）。</summary>
    public string? Id { get; init; }

    /// <summary>引用锚点（<c>REFIDX_…</c>）。</summary>
    public string? RefIdx { get; init; }
}
