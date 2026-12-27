using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Serilog;
using ZipperAIQQ.Agent.Media;

namespace ZipperAIQQ.Server.Media;

/// <summary>
/// 下载图片字节并识别真实 MIME；带一个短期内存缓存。
/// </summary>
/// <remarks>
/// <para>
/// QQ 图片 URL 带 <c>rkey</c>，**几分钟到几十分钟后就会 400**（实测见
/// <c>docs/06-调研/QQ图片链接实测.md</c>）。所以必须在链接还有效时下载，
/// 不能把 URL 直接交给模型（<c>UriContent</c>）让上游再取。
/// </para>
/// <para>
/// 缓存按 <c>fileId</c>（没有则 URL）索引，TTL 30 分钟、总量上限 64MB；
/// 只放内存，不落盘（避免临时链接文件与清理问题）。
/// </para>
/// </remarks>
public sealed class HttpImageFetcher : IImageFetcher
{
    private const long MaxBytes = 8 * 1024 * 1024;
    private const long MaxCacheBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();

    private sealed record CacheEntry(FetchedImage Image, DateTimeOffset At);

    public HttpImageFetcher(HttpClient http, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(logger);

        _http = http;
        _logger = logger;
    }

    public async Task<FetchedImage?> FetchAsync(
        string url, string? fileId, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var key = string.IsNullOrWhiteSpace(fileId) ? url : fileId;
        if (_cache.TryGetValue(key, out var cached) &&
            DateTimeOffset.UtcNow - cached.At < Ttl)
        {
            return cached.Image;
        }

        try
        {
            var current = uri;
            for (var hop = 0; hop <= 3; hop += 1)
            {
                if (!await IsPublicTargetAsync(current, ct).ConfigureAwait(false))
                {
                    _logger.Warning("图片地址不是可访问的公网目标，已拒绝");
                    return null;
                }

                using var response = await _http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    var location = response.Headers.Location;
                    if (hop == 3 || location is null ||
                        !Uri.TryCreate(current, location, out var next) ||
                        (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps))
                    {
                        _logger.Warning("图片重定向无法安全跟随，已拒绝");
                        return null;
                    }

                    current = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    _logger.Warning("图片下载失败：HTTP {Status}", (int)response.StatusCode);
                    return null;
                }

                if (response.Content.Headers.ContentLength is > MaxBytes)
                {
                    _logger.Warning("图片超过上限（{Size} 字节），跳过", response.Content.Headers.ContentLength);
                    return null;
                }

                var bytes = await ReadCappedAsync(response.Content, ct).ConfigureAwait(false);
                if (bytes.Length == 0)
                {
                    return null;
                }

                var mime = ImageProbe.DetectMime(bytes)
                           ?? response.Content.Headers.ContentType?.MediaType
                           ?? "application/octet-stream";

                if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Warning("下载内容不是图片：{Mime}", mime);
                    return null;
                }

                var image = new FetchedImage(bytes, mime);
                Remember(key, image);

                _logger.Information(
                    "图片已下载：mime={Mime} bytes={Bytes} fileId={FileId}",
                    mime, bytes.Length, key);
                return image;
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "图片下载异常：{FileId}", key);
            return null;
        }
    }

    /// <summary>仅允许公网解析结果；每跳重定向重新检查，生产连接回调还会绑定实际公网 IP。</summary>
    internal static async Task<bool> IsPublicTargetAsync(Uri uri, CancellationToken ct)
    {
        if ((uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }
        if (IPAddress.TryParse(uri.DnsSafeHost.Trim('[', ']'), out var literal))
        {
            return IsPublicAddress(literal);
        }
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224
                && !(b[0] == 100 && b[1] is >= 64 and <= 127)
                && !(b[0] == 169 && b[1] == 254)
                && !(b[0] == 172 && b[1] is >= 16 and <= 31)
                && !(b[0] == 192 && b[1] == 168)
                && !(b[0] == 192 && b[1] == 0 && b[2] == 0)
                && !(b[0] == 192 && b[1] == 0 && b[2] == 2)
                && !(b[0] == 198 && b[1] is 18 or 19)
                && !(b[0] == 198 && b[1] == 51 && b[2] == 100)
                && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any) ||
                IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal ||
                address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return false;
            }
            var b = address.GetAddressBytes();
            return b[0] != 0xff && (b[0] & 0xfe) != 0xfc;
        }
        return false;
    }

    /// <summary>生产命名客户端关闭自动重定向，并在连接 DNS 解析出的公网地址时再次约束。</summary>
    internal static SocketsHttpHandler CreateSafeHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = async (context, ct) =>
        {
            Exception? last = null;
            foreach (var address in await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false))
            {
                if (!IsPublicAddress(address))
                {
                    continue;
                }
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException)
                {
                    socket.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                    socket.Dispose();
                }
            }
            throw new HttpRequestException("图片目标不是可连接的公网地址", last);
        },
    };

    private static async Task<byte[]> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
            {
                return [];
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private void Remember(string key, FetchedImage image)
    {
        _cache[key] = new CacheEntry(image, DateTimeOffset.UtcNow);

        var total = _cache.Values.Sum(x => (long)x.Image.Bytes.Length);
        if (total <= MaxCacheBytes)
        {
            return;
        }

        foreach (var old in _cache.OrderBy(x => x.Value.At).Take(_cache.Count / 2))
        {
            _cache.TryRemove(old.Key, out _);
        }
    }
}
