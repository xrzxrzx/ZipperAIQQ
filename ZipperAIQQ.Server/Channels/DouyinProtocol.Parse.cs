using System.Text.Json;
using System.Text.Json.Nodes;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Server.Channels;

public static partial class DouyinProtocol
{
    // ─────────────────────────── 解析：帧 ───────────────────────────

    /// <summary>把一帧文本解析成 <see cref="DouyinFrame"/>；失败返回 <c>false</c> + 中文原因。</summary>
    /// <param name="json">原始帧文本。</param>
    /// <param name="frame">解析结果（失败为 <c>null</c>）。</param>
    /// <param name="error">失败原因（成功为 <c>null</c>）。</param>
    public static bool TryParseFrame(string? json, out DouyinFrame? frame, out string? error)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            frame = null;
            error = "空帧";
            return false;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            frame = null;
            error = $"不是合法 JSON：{ex.Message}";
            return false;
        }

        if (node is not JsonObject root)
        {
            frame = null;
            error = "帧不是 JSON 对象";
            return false;
        }

        var type = GetNonEmpty(root, "type");
        if (type is null)
        {
            frame = null;
            error = "帧缺少 type";
            return false;
        }

        frame = new DouyinFrame(type, root["data"] as JsonObject ?? new JsonObject());
        error = null;
        return true;
    }

    // ─────────────────────────── 解析：各类帧体 ───────────────────────────

    /// <summary>解析 <c>hello</c> 帧体。</summary>
    /// <param name="data">帧体。</param>
    /// <returns>握手信息；<paramref name="data"/> 为 null 时返回 <c>null</c>。</returns>
    public static DouyinHello? ParseHello(JsonObject? data)
    {
        if (data is null)
        {
            return null;
        }

        var capabilities = new List<string>();
        if (data["capabilities"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var capability))
                {
                    capabilities.Add(capability);
                }
            }
        }

        return new DouyinHello(
            Version: GetNonEmpty(data, "version"),
            Platform: GetNonEmpty(data, "platform"),
            SelfId: GetNonEmpty(data, "selfId"),
            Capabilities: capabilities,
            Driver: GetNonEmpty(data, "driver"));
    }

    /// <summary>
    /// 解析 <c>inbound</c> 帧体 → 平台无关的 <see cref="IncomingMessage"/>。
    /// </summary>
    /// <param name="data">帧体。</param>
    /// <param name="platform">平台标识（如 <c>douyin</c>）。</param>
    /// <returns>
    /// 映射结果；**陌生人盒消息**（<c>stranger</c>）、缺会话 ID、缺会话类型等无法定位的情况返回 <c>null</c>。
    /// </returns>
    public static IncomingMessage? ParseInbound(JsonObject? data, string platform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);

        if (data is null)
        {
            return null;
        }

        var kind = StripMessagePrefix(GetString(data, "type"));

        // 陌生人盒第一版不响应（设计 §4.1）：不是映射不出来，是**明确不处理**。
        if (kind == "stranger")
        {
            return null;
        }

        var chatType = kind switch
        {
            "private" => ChatType.Private,
            "group" => ChatType.Group,
            _ => ParseChatType(GetString(data, "chatType")),
        };

        if (chatType is null)
        {
            return null;
        }

        // 会话 ID：原生形状用 threadId；已翻译形状只有 session（"douyin:g123"），从它反推。
        var chatId = GetNonEmpty(data, "threadId") ?? DeriveIdFromSession(GetString(data, "session"), platform);
        if (string.IsNullOrWhiteSpace(chatId))
        {
            return null;
        }

        var segments = new List<MessageSegment>();
        var replyId = GetNonEmpty(data, "replyTo") ?? ExtractReferenceId(data["referenceInfo"]);

        if (data["segments"] is JsonArray translated)
        {
            // §3.3 已翻译形状：segments 直接就是消息段，reply 段也在这里。
            ParseTranslatedSegments(translated, segments, ref replyId);
        }
        else
        {
            ParseNativeContent(data, segments);
            ParseMentions(data["mentions"], segments);
        }

        if (!string.IsNullOrEmpty(replyId))
        {
            // 引用放最前：与 NapCat 的 message 段顺序一致，渲染时「回复某人」在正文之前。
            segments.Insert(0, new ReplySegment(replyId));
        }

        return new IncomingMessage
        {
            Chat = new ChatRef
            {
                Platform = platform,
                Type = chatType.Value,
                Id = chatId,
            },
            Sender = ParseSender(data, chatType.Value),
            Segments = segments,
            OccurredAt = ParseTime(data),
            // RFC 口径：平台消息 ID 只走 EventId，不另设字段（IncomingMessage 的约定）。
            EventId = GetNonEmpty(data, "serverMessageId") ?? GetNonEmpty(data, "messageId"),
            ReplyToMessageId = string.IsNullOrEmpty(replyId) ? null : replyId,
        };
    }

    /// <summary>解析 <c>ack</c> 帧体；缺 <c>requestId</c> 无法配对，返回 <c>null</c>。</summary>
    /// <param name="data">帧体。</param>
    public static DouyinAck? ParseAck(JsonObject? data)
    {
        if (data is null)
        {
            return null;
        }

        var requestId = GetNonEmpty(data, "requestId");
        if (requestId is null)
        {
            return null;
        }

        // 缺 ok 视为成功：只在明确 false 时才算失败，别让老 sidecar 的不完整帧全变失败。
        var ok = GetBool(data, "ok") ?? true;

        return new DouyinAck(
            requestId,
            ok,
            GetNonEmpty(data, "error"),
            GetNonEmpty(data, "code"),
            GetNonEmpty(data, "degraded"),
            GetNonEmpty(data, "via"),
            GetInt(data, "status"),
            GetInt(data, "images"));
    }

    /// <summary>取整数（缺失/非数字 → <c>null</c>）。</summary>
    private static int? GetInt(JsonObject data, string name)
    {
        return data[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
    }

    /// <summary>解析 <c>result</c> 帧体；缺 <c>requestId</c> 无法配对，返回 <c>null</c>。</summary>
    /// <param name="data">帧体。</param>
    public static DouyinQueryResult? ParseResult(JsonObject? data)
    {
        if (data is null)
        {
            return null;
        }

        var requestId = GetNonEmpty(data, "requestId");
        if (requestId is null)
        {
            return null;
        }

        return new DouyinQueryResult(
            RequestId: requestId,
            Ok: GetBool(data, "ok") ?? true,
            Error: GetNonEmpty(data, "error"),
            Contacts: ParseContacts(data),
            Groups: ParseGroups(data))
        {
            Data = data,
        };
    }
}
