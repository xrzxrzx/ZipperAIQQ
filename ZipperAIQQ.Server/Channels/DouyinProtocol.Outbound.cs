using System.Text.Json.Nodes;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Server.Channels;

public static partial class DouyinProtocol
{
    // ─────────────────────────── 序列化：出站 / 查询 ───────────────────────────

    /// <summary>
    /// 本地图片 → base64（不含 `data:` 前缀），供出站 `data` 段直接上传。
    /// </summary>
    /// <remarks>
    /// 为什么需要它：表情目录里的 `file` 允许写**本地路径**（QQ 侧就把路径直接交给 NapCat），
    /// 但 sidecar 在服务器上不保证能访问同一个路径 —— 所以由服务端把字节读出来内联。
    /// 只在「确实存在、且 ≤20 MB」时返回；URL / base64 / 不存在的路径一律 <c>null</c>，
    /// 让调用方走原来的分支，不猜、不吞。
    /// </remarks>
    private static string? TryReadLocalImage(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)
            || candidate.StartsWith("base64://", StringComparison.Ordinal)
            || candidate.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(candidate);
            if (!info.Exists || info.Length == 0 || info.Length > 20L * 1024 * 1024)
            {
                return null;
            }

            return Convert.ToBase64String(File.ReadAllBytes(candidate));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 从 <see cref="ImageSegment.FileId"/> 里取出服务器内联的 base64。
    /// </summary>
    /// <remarks>
    /// 约定来自 <c>CommandRouter.ReplyAsync</c>：服务器生成的图（<c>/status</c>、<c>/help</c>）
    /// 没有 URL，只有 <c>base64://&lt;数据&gt;</c>。QQ 侧直接把它交给 NapCat 的 file 参数，
    /// 抖音侧要拆成独立的 <c>data</c> 字段。
    /// </remarks>
    private static string? TryInlineBase64(string? fileId)
    {
        const string prefix = "base64://";
        return fileId is { Length: > 0 } && fileId.StartsWith(prefix, StringComparison.Ordinal)
            ? fileId[prefix.Length..]
            : null;
    }

    /// <summary>拼一帧 <c>outbound</c>。</summary>
    /// <param name="session">目标会话（<c>ChatRef.SessionId</c>，形如 <c>douyin:g123</c>）。</param>
    /// <param name="segments">消息段（已按 <see cref="SplitText"/> 分过段）。</param>
    /// <param name="replyTo">引用的消息 ID（只在首帧带，后续分段不带）。</param>
    /// <param name="requestId">配对键（每个分段一个）。</param>
    public static string BuildOutbound(
        string session,
        IReadOnlyList<MessageSegment> segments,
        string? replyTo,
        string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);

        var array = new JsonArray();
        foreach (var segment in segments)
        {
            switch (segment)
            {
                case TextSegment text when !string.IsNullOrEmpty(text.Text):
                    array.Add(Segment("text", "text", text.Text));
                    break;

                case MentionSegment mention when IsNumericUserId(mention.UserId):
                    array.Add(new JsonObject
                    {
                        ["type"] = "mention",
                        ["userId"] = mention.UserId,
                    });
                    break;

                case MentionSegment mention:
                    // 群 @ 要求数字 uid（设计 §10 风险 7）：非法就降级成纯文本，
                    // 别把整条消息赔进去。
                    array.Add(Segment("text", "text", "@" + mention.UserId));
                    break;

                case ImageSegment image:
                    // 本地路径（表情目录里的 `file`、或 `/status` 生成的临时图）：
                    // QQ 那边直接把路径交给 NapCat；抖音这边必须**把字节读出来**内联成 base64，
                    // 因为 sidecar 在服务器上不保证能访问同一个路径（2026-11-22）。
                    var localInline = TryReadLocalImage(image.Url) ?? TryReadLocalImage(image.FileId);
                    if (localInline is { Length: > 0 })
                    {
                        array.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = localInline,
                        });
                    }
                    else if (!string.IsNullOrEmpty(image.Url))
                    {
                        array.Add(Segment("image", "url", image.Url));
                    }
                    else if (TryInlineBase64(image.FileId) is { Length: > 0 } inline)
                    {
                        // 服务器自己生成的图（/status、/help 等）没有 URL，只有 base64 ——
                        // CommandRouter 把它放在 FileId 里（QQ 侧直接交给 NapCat 的 file 参数）。
                        // 抖音这边要拆出来走 `data`，否则 sidecar 只会收到一句「[图片]」。
                        array.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["data"] = inline,
                        });
                    }
                    else
                    {
                        // 只有 FileId 又没有 base64：sidecar 拿不到任何字节，明确降级而不是静默丢。
                        array.Add(Segment("text", "text", "[图片]"));
                    }

                    break;

                case ReplySegment:
                    // 引用由帧级 replyTo 承载，不再单独进 segments（避免 sidecar 里重复表达）。
                    break;

                case FaceSegment:
                case MfaceSegment:
                    // 抖音底座没有表情发送能力（sidecar 的 CAPABILITIES 只有 text / image）。
                    // 以前这两类段落到 default 分支，被拼成「[表情]」「[表情包]」**当文字发出去**（BUG-4）。
                    // 现在直接跳过、什么都不加；由上层按能力回告模型怎么改
                    // （见 SendMessageTool 的能力感知描述 —— 没 Face 的平台教它别写 [表情:名字]）。
                    break;

                default:
                    array.Add(Segment("text", "text", $"[{GetSegmentLabel(segment)}]"));
                    break;
            }
        }

        var data = new JsonObject
        {
            ["session"] = session,
            ["segments"] = array,
            ["requestId"] = requestId,
        };

        if (!string.IsNullOrEmpty(replyTo))
        {
            data["replyTo"] = replyTo;
        }

        return Frame(DouyinFrameTypes.Outbound, data);
    }

    /// <summary>拼一帧 <c>query.contacts</c> / <c>query.groups</c>。</summary>
    /// <param name="type">帧类型（<see cref="DouyinFrameTypes.QueryContacts"/> 或 <see cref="DouyinFrameTypes.QueryGroups"/>）。</param>
    /// <param name="requestId">配对键。</param>
    public static string BuildQuery(string type, string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);

        return Frame(type, new JsonObject { ["requestId"] = requestId });
    }

    /// <summary>
    /// 拼一帧媒体请求（<c>media.video</c> / <c>media.frames</c> / <c>media.audio</c>）。
    /// </summary>
    /// <param name="type">帧类型（见 <see cref="DouyinFrameTypes.MediaVideo"/> 等）。</param>
    /// <param name="requestId">配对键。</param>
    /// <param name="payload">业务参数（<c>itemId</c> / <c>timesMs</c> / <c>startMs</c> …）。</param>
    /// <remarks>
    /// 与 <see cref="BuildQuery"/> 的差别只有「带不带参数」；合并成一个方法会让好友/群那两个调用点
    /// 平白多传一个空对象，所以保持两条。参数节点**先克隆**：直接挂到新对象上会因"已有父节点"抛出。
    /// </remarks>
    public static string BuildMediaRequest(string type, string requestId, JsonObject payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(payload);

        var data = new JsonObject { ["requestId"] = requestId };
        foreach (var (key, value) in payload)
        {
            data[key] = value?.DeepClone();
        }

        return Frame(type, data);
    }

    /// <summary>登录控制帧（服务端 → sidecar）：<c>login.start</c> / <c>login.logout</c>。</summary>
    public static string BuildLoginCommand(string type) => Frame(type, new JsonObject());

    /// <summary>
    /// 把超长文本按 <paramref name="maxChars"/> 切成若干段，**不切断代理对**。
    /// </summary>
    /// <param name="text">原文。</param>
    /// <param name="maxChars">每段最大字符数（douyin-im 单条 ≤ 16000）。</param>
    /// <remarks>
    /// 切在代理对中间会留下半个字符：JSON 里是非法 <c>\ud83d</c>，抖音侧要么报错要么发出去是乱码。
    /// </remarks>
    public static IReadOnlyList<string> SplitText(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        if (maxChars <= 0 || text.Length <= maxChars)
        {
            return [text];
        }

        var chunks = new List<string>();
        var start = 0;

        while (start < text.Length)
        {
            var length = Math.Min(maxChars, text.Length - start);

            // 截断点落在高代理上 → 退一格；下一段从低代理开始，配对完整。
            if (start + length < text.Length
                && char.IsHighSurrogate(text[start + length - 1])
                && char.IsLowSurrogate(text[start + length]))
            {
                length--;
            }

            // maxChars == 1 且首字符就是高代理：躲不开，硬切（否则死循环）。
            if (length <= 0)
            {
                length = 1;
            }

            chunks.Add(text.Substring(start, length));
            start += length;
        }

        return chunks;
    }
}
