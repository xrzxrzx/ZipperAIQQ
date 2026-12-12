using System.Collections.Concurrent;
using Serilog;
using ZipperAIQQ.Channel.Failures;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// 富媒体转存：公网 URL → <c>file_info</c>（带缓存）。
/// </summary>
/// <remarks>
/// <para>
/// 官方发媒体不是"直接贴 URL"：先 <c>POST /v2/groups|users/{openid}/files</c> 换一个
/// <c>file_info</c>（实测返回 <c>ttl=86400</c>），再用 <c>msg_type=7</c> 发出去。
/// </para>
/// <para>
/// 缓存按 <c>(目标, 文件类型, url)</c> 建键，按平台给的 <c>ttl</c> 过期：
/// 同一条消息重发（或重试）时不必再走一次转存。平台没给 ttl 时按实测的 24 h 兜底。
/// </para>
/// </remarks>
public sealed class QqBotMediaUploader
{
    /// <summary>文件类型：图片。</summary>
    public const int FileTypeImage = 1;

    /// <summary>文件类型：视频。</summary>
    public const int FileTypeVideo = 2;

    /// <summary>文件类型：语音。</summary>
    public const int FileTypeVoice = 3;

    /// <summary>文件类型：普通文件。</summary>
    public const int FileTypeFile = 4;

    /// <summary>平台没给 ttl 时的兜底（实测值 86400 s）。</summary>
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);

    private readonly IQqBotApiClient _api;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, CachedFileInfo> _cache = new(StringComparer.Ordinal);

    public QqBotMediaUploader(IQqBotApiClient api, TimeProvider? timeProvider, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(logger);

        _api = api;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>
    /// 取（必要时新建）<c>file_info</c>。
    /// </summary>
    /// <param name="isGroup">群聊还是单聊（接口路径不同）。</param>
    /// <param name="openId">群 / 用户的 openid。</param>
    /// <param name="fileType">见 <c>FileType*</c> 常量。</param>
    /// <param name="url">**公网可访问**的地址（官方只接受 URL 上传）。</param>
    public async Task<string> EnsureFileInfoAsync(
        bool isGroup, string openId, int fileType, string url, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(openId);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        var key = $"{fileType}|{openId}|{url}";
        if (_cache.TryGetValue(key, out var cached) && _time.GetUtcNow() < cached.ExpiresAt)
        {
            return cached.FileInfo;
        }

        var result = await _api.UploadFileAsync(isGroup, openId, fileType, url, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(result.FileInfo))
        {
            throw new ChannelSendFailedException(
                QqBotChannel.PlatformName, "富媒体转存失败：响应里没有 file_info（40034004 口径）");
        }

        var ttl = result.TtlSeconds > 0 ? TimeSpan.FromSeconds(result.TtlSeconds) : DefaultTtl;
        _cache[key] = new CachedFileInfo(result.FileInfo, _time.GetUtcNow() + ttl);

        _logger.Debug(
            "富媒体已转存（type={FileType}，ttl={Ttl} 秒，缓存项 {Count}）",
            fileType, (int)ttl.TotalSeconds, _cache.Count);

        PruneExpired();
        return result.FileInfo;
    }

    /// <summary>清空缓存（测试 / 排障用）。</summary>
    public void Clear() => _cache.Clear();

    private void PruneExpired()
    {
        if (_cache.Count < 32)
        {
            return;
        }

        var now = _time.GetUtcNow();
        foreach (var (key, entry) in _cache)
        {
            if (now >= entry.ExpiresAt)
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    private sealed record CachedFileInfo(string FileInfo, DateTimeOffset ExpiresAt);
}
