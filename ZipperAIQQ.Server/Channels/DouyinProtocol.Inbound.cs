using System.Text.Json;
using System.Text.Json.Nodes;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Server.Channels;

public static partial class DouyinProtocol
{
    // ─────────────────────────── 内部：入站映射 ───────────────────────────

    /// <summary>原生形状：<c>content.kind</c> + 顶层 <c>text</c>。</summary>
    private static void ParseNativeContent(JsonObject data, List<MessageSegment> segments)
    {
        if (data["content"] is not JsonObject content)
        {
            // 没有 content 但有裸 text：当纯文本处理（兼容手写帧）
            var bare = GetNonEmpty(data, "text");
            if (bare is not null)
            {
                segments.Add(new TextSegment(bare));
            }

            return;
        }

        var kind = GetString(content, "kind") ?? GetString(data, "contentKind");

        switch (kind)
        {
            case "text":
                var text = GetNonEmpty(content, "text") ?? GetNonEmpty(data, "text");
                if (text is not null)
                {
                    segments.Add(new TextSegment(text));
                }

                break;

            case "image":
                var url = GetNonEmpty(content, "url")
                    ?? GetNonEmpty(content, "uri")
                    ?? GetNonEmpty(content, "imageUrl");
                segments.Add(new ImageSegment(Url: url, FileId: null));
                break;

            // 语音（BUG-03）：**只把地址递上来，转写不在协议层做** ——
            // FR-1.5 的口径是「转写在通道层完成，上层只读 RecordSegment.Text」，
            // 协议层是个纯函数，它拿不到 ISpeechTranscriber，也不该等一次网络调用。
            case "audio":
            case "record":
            case "voice":
            {
                var voiceUrl = GetNonEmpty(content, "url")
                    ?? GetNonEmpty(content, "uri")
                    ?? GetNonEmpty(content, "audioUrl");
                segments.Add(voiceUrl is null
                    // 没有地址：与今天一致，退化成占位（至少让模型知道"对方发了条语音"）
                    ? new TextSegment("[语音]")
                    // FileId 留 null：抖音没有 OneBot 那种 record.file，别伪造一个
                    : new RecordSegment(FileId: null, Url: voiceUrl, Text: null, Transcriber: null));
                break;
            }

            // 第一版不解析这几种（设计 §1.2 / §4.1）：降级**可读占位**，别让 AI 以为什么都没发。
            case "video":
                segments.Add(new TextSegment("[视频]"));
                break;

            case "emoji":
            case "sticker":
                segments.Add(new TextSegment("[表情]"));
                break;

            case "file":
                segments.Add(new TextSegment("[文件]"));
                break;

            default:
                segments.Add(new TextSegment($"[{kind ?? "未知内容"}]"));
                break;
        }
    }

    /// <summary>原生形状的 <c>mentions[]</c>：元素可能是对象或裸字符串。</summary>
    private static void ParseMentions(JsonNode? node, List<MessageSegment> segments)
    {
        if (node is not JsonArray array)
        {
            return;
        }

        foreach (var item in array)
        {
            var userId = item switch
            {
                JsonObject obj => GetNonEmpty(obj, "userId") ?? GetNonEmpty(obj, "uid"),
                JsonValue value when value.TryGetValue<string>(out var raw) => raw,
                _ => null,
            };

            if (string.IsNullOrWhiteSpace(userId))
            {
                continue;
            }

            if (IsNumericUserId(userId))
            {
                segments.Add(new MentionSegment(userId));
            }
            else
            {
                // uid 非数字：群 @ 在 douyin-im 里要求数字 uid（设计 §10 风险 7），入站降级纯文本。
                var nickname = (item as JsonObject) is { } obj
                    ? GetNonEmpty(obj, "nickname") ?? GetNonEmpty(obj, "displayName")
                    : null;
                segments.Add(new TextSegment($"@{nickname ?? userId}"));
            }
        }
    }

    /// <summary>已翻译形状的 <c>segments[]</c>；顺带把 <c>reply</c> 段并进引用 ID。</summary>
    private static void ParseTranslatedSegments(
        JsonArray array,
        List<MessageSegment> segments,
        ref string? replyId)
    {
        foreach (var item in array)
        {
            if (item is not JsonObject segment)
            {
                continue;
            }

            switch (GetString(segment, "type"))
            {
                case "text":
                    var text = GetString(segment, "text");
                    if (!string.IsNullOrEmpty(text))
                    {
                        segments.Add(new TextSegment(text));
                    }

                    break;

                case "mention":
                case "at":
                    var userId = GetNonEmpty(segment, "userId") ?? GetNonEmpty(segment, "uid");
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        break;
                    }

                    segments.Add(IsNumericUserId(userId)
                        ? new MentionSegment(userId)
                        : new TextSegment($"@{GetNonEmpty(segment, "nickname") ?? userId}"));
                    break;

                case "image":
                    segments.Add(new ImageSegment(
                        Url: GetNonEmpty(segment, "url"),
                        FileId: GetNonEmpty(segment, "fileId") ?? GetNonEmpty(segment, "file")));
                    break;

                // 语音（BUG-03）：sidecar 现在会把语音地址翻成 `{type:"audio", url}`，
                // 这里同样只产出 RecordSegment —— 转写交给通道层（见 DouyinChannel.TranscribeVoiceAsync）。
                case "audio":
                case "record":
                {
                    var voiceUrl = GetNonEmpty(segment, "url");
                    segments.Add(voiceUrl is null
                        ? new TextSegment("[语音]")
                        : new RecordSegment(FileId: null, Url: voiceUrl, Text: null, Transcriber: null));
                    break;
                }

                case "reply":
                    // 引用已由帧级 replyTo 表达；这里只补齐缺失的 ID。
                    replyId ??= GetNonEmpty(segment, "messageId") ?? GetNonEmpty(segment, "id");
                    break;

                default:
                    segments.Add(new TextSegment($"[{GetString(segment, "type") ?? "未知"}]"));
                    break;
            }
        }
    }

    /// <summary>发送者：原生形状给 <c>sender</c> 对象或扁平的 <c>senderUid</c> 等字段。</summary>
    private static SenderInfo ParseSender(JsonObject data, ChatType chatType)
    {
        var sender = data["sender"] as JsonObject;
        var nickname = GetNonEmpty(sender, "nickname")
            ?? GetNonEmpty(data, "senderNickname")
            ?? GetNonEmpty(data, "senderName");
        var displayName = GetNonEmpty(sender, "displayName") ?? GetNonEmpty(data, "senderDisplayName");

        return new SenderInfo
        {
            UserId = GetNonEmpty(sender, "userId")
                ?? GetNonEmpty(sender, "uid")
                ?? GetNonEmpty(data, "senderUid")
                ?? UnknownUser,
            Nickname = nickname,
            // 群昵称：抖音事件里对应 displayName（与 QQ 的 card 不同名）。
            // ⚠️ 这条映射未真机验证：若 displayName 其实就是昵称，会显示成「名字（名字）」。
            GroupCard = chatType == ChatType.Group
                && displayName is not null
                && !string.Equals(displayName, nickname, StringComparison.Ordinal)
                    ? displayName
                    : null,
            // 私聊能进来 → 视为好友；群聊是不是好友事件里没有（与 NapCat 同口径）。
            IsFriend = chatType == ChatType.Private,
        };
    }

    /// <summary><c>referenceInfo</c> 可能是对象（<c>serverMessageId</c>）也可能是裸字符串。</summary>
    private static string? ExtractReferenceId(JsonNode? node) => node switch
    {
        JsonObject obj => GetNonEmpty(obj, "serverMessageId") ?? GetNonEmpty(obj, "messageId"),
        JsonValue value when value.TryGetValue<string>(out var raw) => raw,
        _ => null,
    };

    /// <summary>
    /// 从 <c>session</c>（<c>{platform}:{g|p}{id}</c>）反推会话 ID。
    /// </summary>
    /// <remarks>只在没给 <c>threadId</c> 时用：已翻译形状只带 session。</remarks>
    private static string? DeriveIdFromSession(string? session, string platform)
    {
        if (string.IsNullOrWhiteSpace(session))
        {
            return null;
        }

        var prefix = platform + ":";
        var rest = session.StartsWith(prefix, StringComparison.Ordinal)
            ? session[prefix.Length..]
            : session;

        if (rest.Length > 0 && (rest[0] == 'g' || rest[0] == 'p'))
        {
            rest = rest[1..];
        }

        return string.IsNullOrWhiteSpace(rest) ? null : rest;
    }

    // ─────────────────────────── 内部：查询结果 ───────────────────────────

    private static IReadOnlyList<ContactInfo> ParseContacts(JsonObject data)
    {
        if (FindResultArray(data, "contacts") is not { } array)
        {
            return [];
        }

        var contacts = new List<ContactInfo>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject obj)
            {
                continue;
            }

            var userId = GetNonEmpty(obj, "userId") ?? GetNonEmpty(obj, "uid");
            if (userId is null)
            {
                continue;
            }

            contacts.Add(new ContactInfo(
                UserId: userId,
                Nickname: GetNonEmpty(obj, "nickname") ?? userId,
                Remark: GetNonEmpty(obj, "remark")));
        }

        return contacts;
    }

    private static IReadOnlyList<GroupInfo> ParseGroups(JsonObject data)
    {
        if (FindResultArray(data, "groups") is not { } array)
        {
            return [];
        }

        var groups = new List<GroupInfo>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject obj)
            {
                continue;
            }

            var groupId = GetNonEmpty(obj, "groupId") ?? GetNonEmpty(obj, "id");
            if (groupId is null)
            {
                continue;
            }

            groups.Add(new GroupInfo(
                GroupId: groupId,
                Name: GetNonEmpty(obj, "name") ?? groupId,
                MemberCount: (int)(GetLong(obj, "memberCount") ?? 0),
                MaxMemberCount: (int)(GetLong(obj, "maxMemberCount") ?? 0)));
        }

        return groups;
    }

    /// <summary>
    /// 结果数组：优先取 <c>contacts</c> / <c>groups</c> 键，取不到再看裸 <c>data</c> 数组。
    /// </summary>
    /// <remarks>
    /// 裸 <c>data</c> 兜底是给「sidecar 直接回数组」的写法留的路；
    /// 两个解析器各自按字段过滤，所以同一个数组喂进来不会互相污染。
    /// </remarks>
    private static JsonArray? FindResultArray(JsonObject data, string key) =>
        data[key] as JsonArray ?? data["data"] as JsonArray;

    // ─────────────────────────── 内部：小工具 ───────────────────────────

    /// <summary>拼外层帧：<c>{type, time, data}</c>。</summary>
    private static string Frame(string type, JsonObject data) =>
        JsonSerializer.Serialize(new JsonObject
        {
            ["type"] = type,
            ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["data"] = data,
        });

    private static JsonObject Segment(string type, string key, string value) => new()
    {
        ["type"] = type,
        [key] = value,
    };

    private static string? StripMessagePrefix(string? type) =>
        type is null ? null
        : type.StartsWith("message.", StringComparison.Ordinal) ? type["message.".Length..]
        : type;

    private static ChatType? ParseChatType(string? chatType) => chatType switch
    {
        "private" => ChatType.Private,
        "group" => ChatType.Group,
        _ => null,
    };

    private static string GetSegmentLabel(MessageSegment segment) => segment switch
    {
        FaceSegment => "表情",
        MfaceSegment => "表情包",
        RecordSegment => "语音",
        ReplySegment => "引用",
        _ => "不支持的消息",
    };

    /// <summary>群 @ 要求数字 uid（设计 §10 风险 7）。</summary>
    private static bool IsNumericUserId(string userId) =>
        userId.Length > 0 && userId.All(char.IsAsciiDigit);

    /// <summary>
    /// 平台时间戳 → <see cref="DateTimeOffset"/>。
    /// </summary>
    /// <remarks>
    /// douyin-im 用毫秒；顺手容忍秒（手写帧 / 老版本）。**只在完全缺失时**退回 <c>UtcNow</c>，
    /// 绝不拿本地时钟顶替已有时间戳（FR-15.1）。
    /// </remarks>
    private static DateTimeOffset ParseTime(JsonObject data)
    {
        var raw = GetLong(data, "time") ?? 0;
        if (raw <= 0)
        {
            return DateTimeOffset.UtcNow;
        }

        return raw >= 100_000_000_000
            ? DateTimeOffset.FromUnixTimeMilliseconds(raw)
            : DateTimeOffset.FromUnixTimeSeconds(raw);
    }

    private static string? GetString(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        return node switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => node.ToJsonString(),
        };
    }

    /// <summary>解析登录二维码帧（<c>login.qr</c>）。缺 base64 时返回 null。</summary>
    public static DouyinLoginQr? ParseLoginQr(JsonObject? data)
    {
        var base64 = GetNonEmpty(data, "qrcodeBase64") ?? GetNonEmpty(data, "qrCodeBase64");
        return base64 is null ? null : new DouyinLoginQr(base64);
    }

    /// <summary>
    /// 解析登录挑战帧（<c>login.challenge</c>）。
    /// 缺 <c>kind</c> 或 kind 认不出 → <c>null</c>（**不假装能处理**不认识的挑战）。
    /// </summary>
    public static DouyinLoginChallenge? ParseChallenge(JsonObject? data)
    {
        var kind = GetNonEmpty(data, "kind");
        if (kind is null || !DouyinChallengeKind.IsKnown(kind))
        {
            return null;
        }

        return new DouyinLoginChallenge(
            kind.Trim().ToLowerInvariant(),
            GetNonEmpty(data, "hint"),
            GetNonEmpty(data, "bgBase64"),
            GetNonEmpty(data, "pieceBase64"));
    }

    /// <summary>拼一帧 <c>login.challenge.answer</c>（Server → sidecar）。</summary>
    /// <param name="kind">挑战类型（<see cref="DouyinChallengeKind"/>）。</param>
    /// <param name="value">用户答案（短信码 / 滑块偏移像素）。</param>
    public static string BuildChallengeAnswer(string kind, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        return Frame(DouyinFrameTypes.LoginChallengeAnswer, new JsonObject
        {
            ["kind"] = kind,
            ["value"] = value,
        });
    }

    /// <summary>解析浏览器体征帧（<c>browser.state</c>）。缺 page 时返回 <c>null</c>。</summary>
    public static DouyinBrowserState? ParseBrowserState(JsonObject? data)
    {
        var page = GetNonEmpty(data, "page");
        if (page is null)
        {
            return null;
        }

        var memory = GetLong(data, "memoryMb") ?? 0;
        return new DouyinBrowserState(
            Page: page,
            MemoryMb: (int)Math.Clamp(memory, 0, int.MaxValue),
            LastAction: GetNonEmpty(data, "lastAction"),
            Note: GetNonEmpty(data, "note"));
    }

    /// <summary>解析登录状态帧（<c>login.state</c>）。缺 state 时返回 null。</summary>
    public static DouyinLoginStateFrame? ParseLoginState(JsonObject? data)
    {
        var state = GetNonEmpty(data, "state");
        if (state is null)
        {
            return null;
        }

        return new DouyinLoginStateFrame(
            state,
            GetNonEmpty(data, "selfId") ?? GetNonEmpty(data, "uid"),
            GetNonEmpty(data, "nickname"),
            GetNonEmpty(data, "message") ?? GetNonEmpty(data, "error"));
    }

    private static string? GetNonEmpty(JsonObject? obj, string key)
    {
        var value = GetString(obj, key);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static long? GetLong(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var asLong))
        {
            return asLong;
        }

        if (value.TryGetValue<double>(out var asDouble))
        {
            return (long)asDouble;
        }

        if (value.TryGetValue<string>(out var asText) && long.TryParse(asText, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool? GetBool(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<bool>(out var asBool))
        {
            return asBool;
        }

        return value.TryGetValue<string>(out var asText) && bool.TryParse(asText, out var parsed)
            ? parsed
            : null;
    }
}
