namespace ZipperAIQQ.Channel.QqBot.Dto;

/// <summary>
/// 富媒体上传的返回（<c>{file_info, file_uuid, ttl}</c>）。
/// </summary>
/// <remarks>实测 <c>ttl=86400</c>（24 h）⇒ <c>file_info</c> 可按这个窗口缓存，避免重复转存。</remarks>
public sealed record QqBotMediaUploadResult
{
    /// <summary>转存凭证（发 <c>msg_type=7</c> 时用）。</summary>
    public string? FileInfo { get; init; }

    /// <summary>平台侧文件 id（诊断用）。</summary>
    public string? FileUuid { get; init; }

    /// <summary>凭证剩余寿命（秒）；0 = 平台没给。</summary>
    public int TtlSeconds { get; init; }
}
