using System.Globalization;
using System.Text.Json.Nodes;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// 官方网关事件 → 平台无关模型（**纯函数、无 IO**）。
/// </summary>
/// <remarks>
/// <para>
/// intents = <c>1&lt;&lt;25</c> 覆盖的入站事件里，只有下面这几类会变成 <see cref="InboundEvent"/>：
/// </para>
/// <list type="table">
///   <item><term>GROUP_AT_MESSAGE_CREATE</term><description>群内 @ 机器人 → 消息 + <see cref="MentionSegment"/>(自己)</description></item>
///   <item><term>GROUP_MESSAGE_CREATE</term><description>群内非 @ 消息（实测推，前提是群主开了全量接收）</description></item>
///   <item><term>C2C_MESSAGE_CREATE</term><description>单聊</description></item>
///   <item><term>GROUP_MEMBER_ADD / REMOVE、FRIEND_ADD、GROUP_JOIN_REQUEST</term><description>→ <see cref="IncomingNotice"/></description></item>
///   <item><term>GROUP_ADD_ROBOT / GROUP_DEL_ROBOT / FRIEND_DEL / …</term><description>→ <see cref="NoticeType.Unknown"/>，原样保留 <see cref="IncomingNotice.RawType"/></description></item>
/// </list>
/// <para>
/// ⚠️ 两条最容易写错的（都实测踩过）：
/// </para>
/// <list type="number">
///   <item><b>图片 / 语音消息的 <c>content</c> 是空串</b>，媒体全在 <c>attachments[]</c>；
///         判空必须用「content 非空 **或** attachments 非空」，只看 content 会**吞掉所有图片语音**；</item>
///   <item>引用锚点是 <c>message_scene.ext</c> 里的 <c>msg_idx</c>（<c>REFIDX_…</c>），
///         **不是**消息 <c>id</c>。</item>
/// </list>
/// </remarks>
public static class QqBotEventMapper
{
    /// <summary>READY 的类型串（连接就绪，不是业务事件）。</summary>
    public const string ReadyType = "READY";

    /// <summary>
    /// RESUMED 的类型串（<c>op=6</c> Resume 成功，不是业务事件）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="ReadyType"/> 同一口径：映射成 <c>null</c>。
    /// 漏下去会被 <c>MapNotice</c> 的兜底分支变成 <c>NoticeType.Unknown</c> 通知，
    /// 编排层于是收到一条"有人做了点什么"的假事件。
    /// </remarks>
    public const string ResumedType = "RESUMED";

    /// <summary>群内 @ 机器人。</summary>
    public const string GroupAtMessage = "GROUP_AT_MESSAGE_CREATE";

    /// <summary>群内普通消息。</summary>
    public const string GroupMessage = "GROUP_MESSAGE_CREATE";

    /// <summary>单聊消息。</summary>
    public const string C2CMessage = "C2C_MESSAGE_CREATE";

    /// <summary>
    /// 把一整帧网关报文（<c>{"op":0,"s":..,"t":"..","d":{..}}</c>）映射成入站事件。
    /// </summary>
    /// <param name="frame">原始帧（<c>op != 0</c> 的心跳 / Hello / ACK 一律返回 <c>null</c>）。</param>
    /// <param name="platform">平台标识（<c>qqbot</c>）。</param>
    /// <param name="selfMentionId">
    /// 入站 @ 判定要用的**自身 id**，即 READY 的 <c>user.id</c>（= 通道的 <c>SelfId</c>，
    /// 编排层比对的就是它）。@ 事件会带一个 <see cref="MentionSegment"/>(这个值)。
    /// 传 <c>null</c> 就不加这个片段 —— 拿不到身份时不编一个假 id。
    /// <para>
    /// ⚠️ **不是** <c>bot_state.member_openid</c>（群内身份）：那个只用于出站 @ 标签
    /// （<c>&lt;qqbot-at-user id="…"/&gt;</c>），两个值不相等，混用会让 @ 判定静默失效（P0-1）。
    /// </para>
    /// </param>
    public static InboundEvent? Map(JsonNode? frame, string platform, string? selfMentionId = null)
    {
        if (frame is not JsonObject root)
        {
            return null;
        }

        if (QqBotJson.ReadInt(root, "op") != 0)
        {
            return null;
        }

        return MapDispatch(
            QqBotJson.ReadOptional(root, "t"),
            root["d"] as JsonObject,
            platform,
            selfMentionId);
    }

    /// <summary>按类型串 + <c>d</c> 映射（供网关回调直接调用，省一次重组帧）。</summary>
    /// <param name="type">事件类型串（<c>t</c>）。</param>
    /// <param name="data">事件体（<c>d</c>）。</param>
    /// <param name="platform">平台标识。</param>
    /// <param name="selfMentionId">
    /// 入站 @ 判定用的自身 id = READY 的 <c>user.id</c>；语义同 <see cref="Map"/>。
    /// </param>
    public static InboundEvent? MapDispatch(
        string? type,
        JsonObject? data,
        string platform,
        string? selfMentionId = null)
    {
        if (string.IsNullOrWhiteSpace(type) || data is null)
        {
            return null;
        }

        return type switch
        {
            ReadyType => null,
            ResumedType => null,
            GroupAtMessage => MapMessage(data, platform, isGroup: true, isAt: true, selfMentionId),
            GroupMessage => MapMessage(data, platform, isGroup: true, isAt: false, selfMentionId),
            C2CMessage => MapMessage(data, platform, isGroup: false, isAt: false, selfMentionId),
            _ => MapNotice(type, data, platform),
        };
    }

    /// <summary>从 <c>message_scene.ext</c> 里取一个 <c>key=value</c>（如 <c>msg_idx</c> / <c>auth_token</c>）。</summary>
    /// <remarks>值本身可能含 <c>=</c>（base64 填充），所以只按**第一个** <c>=</c> 切。</remarks>
    public static string? ReadSceneExt(JsonObject? data, string key)
    {
        if (data?["message_scene"] is not JsonObject scene || scene["ext"] is not JsonArray ext)
        {
            return null;
        }

        foreach (var item in ext)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var text) || text is null)
            {
                continue;
            }

            var index = text.IndexOf('=', StringComparison.Ordinal);
            if (index <= 0)
            {
                continue;
            }

            if (string.Equals(text[..index], key, StringComparison.Ordinal))
            {
                var raw = text[(index + 1)..];
                return string.IsNullOrWhiteSpace(raw) ? null : raw;
            }
        }

        return null;
    }

    private static IncomingMessage? MapMessage(
        JsonObject d,
        string platform,
        bool isGroup,
        bool isAt,
        string? selfMentionId)
    {
        var author = d["author"] as JsonObject;

        // 自激过滤（口径同已归档的 OneBot 通道）：平台实测不推机器人自己的消息，
        // 但"不推"是观察不是契约，所以仍然按字段判一次。
        if (author is not null && QqBotJson.ReadBool(author, "bot"))
        {
            return null;
        }

        var chatId = isGroup
            ? QqBotJson.ReadOptional(d, "group_openid") ?? QqBotJson.ReadOptional(d, "group_id")
            : QqBotJson.ReadOptional(author, "user_openid") ?? QqBotJson.ReadOptional(d, "openid");

        if (string.IsNullOrWhiteSpace(chatId))
        {
            return null;
        }

        var segments = new List<MessageSegment>();

        // @ 片段里的 id 必须与编排层的 selfId 同源（READY 的 user.id），
        // 否则 ReplyModeDecider.IsMentioned 的整串相等比对永远不成立（P0-1）。
        if (isAt && !string.IsNullOrWhiteSpace(selfMentionId))
        {
            segments.Add(new MentionSegment(selfMentionId));
        }

        // ⚠️ 判据是「content 非空 **或** attachments 非空」：
        //    图片 / 语音的 content 是空串（实测），只判 content 会把它们全吞掉。
        var content = QqBotJson.ReadOptional(d, "content");
        if (!string.IsNullOrEmpty(content))
        {
            segments.Add(new TextSegment(content));
        }

        AppendAttachments(d, segments);

        if (segments.Count == 0)
        {
            return null; // 既无正文也无附件：空消息，不往上游送
        }

        var userId = QqBotJson.ReadOptional(author, "member_openid")
            ?? QqBotJson.ReadOptional(author, "user_openid")
            ?? QqBotJson.ReadOptional(author, "id")
            ?? "unknown";

        var sender = new SenderInfo
        {
            UserId = userId,
            Nickname = QqBotJson.ReadOptional(author, "username"),
            GroupCard = isGroup ? QqBotJson.ReadOptional(author, "member_nickname") : null,
            GroupRole = isGroup ? QqBotJson.ReadOptional(author, "member_role") : null,
            IsFriend = !isGroup,
        };

        return new IncomingMessage
        {
            Chat = new ChatRef
            {
                Platform = platform,
                Type = isGroup ? ChatType.Group : ChatType.Private,
                Id = chatId,
            },
            OccurredAt = ReadTimestamp(d),
            EventId = QqBotJson.ReadOptional(d, "id"),
            Sender = sender,
            Segments = segments,
            // 引用锚点：REFIDX_…，**不是**消息 id
            ReplyToMessageId = ReadSceneExt(d, "msg_idx"),
        };
    }

    private static void AppendAttachments(JsonObject d, List<MessageSegment> segments)
    {
        if (d["attachments"] is not JsonArray attachments)
        {
            return;
        }

        foreach (var item in attachments)
        {
            if (item is not JsonObject attachment)
            {
                continue;
            }

            var contentType = QqBotJson.ReadOptional(attachment, "content_type")
                ?? QqBotJson.ReadOptional(attachment, "type")
                ?? string.Empty;
            var url = QqBotJson.ReadOptional(attachment, "url");
            var fileName = QqBotJson.ReadOptional(attachment, "filename");
            var size = QqBotJson.ReadLong(attachment, "size");

            if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                segments.Add(new ImageSegment(url, fileName));
                continue;
            }

            if (string.Equals(contentType, "voice", StringComparison.OrdinalIgnoreCase))
            {
                // 官方直给转写（实测 asr_refer_text）+ 可下载 WAV（voice_wav_url）：
                // 所以 qqbot 上不需要 DS ASR / silk 解码 / ffmpeg 那一条链。
                segments.Add(new RecordSegment(
                    FileId: fileName,
                    Url: QqBotJson.ReadOptional(attachment, "voice_wav_url") ?? url,
                    Text: QqBotJson.ReadOptional(attachment, "asr_refer_text"),
                    Transcriber: "qqbot"));
                continue;
            }

            // 视频 / 文件 / 卡片：**不假装解析**，降级成文本占位（迁移方案 B1 入站口径）
            if (contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            {
                segments.Add(new TextSegment("[视频]"));
                continue;
            }

            if (string.Equals(contentType, "file", StringComparison.OrdinalIgnoreCase))
            {
                segments.Add(new TextSegment(
                    string.IsNullOrWhiteSpace(fileName) ? "[文件]" : $"[文件:{fileName}]"));
                continue;
            }

            if (contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                // 非 "voice" 的音频（如音频文件）：按文件处理，不冒充语音消息
                segments.Add(new TextSegment(
                    string.IsNullOrWhiteSpace(fileName) ? "[音频]" : $"[音频:{fileName}]"));
                continue;
            }

            var placeholder = string.IsNullOrWhiteSpace(fileName)
                ? $"[附件{(size is > 0 ? $":{size}B" : string.Empty)}]"
                : $"[附件:{fileName}]";
            segments.Add(new TextSegment(placeholder));
        }
    }

    private static IncomingNotice? MapNotice(string type, JsonObject d, string platform)
    {
        var groupId = QqBotJson.ReadOptional(d, "group_openid") ?? QqBotJson.ReadOptional(d, "group_id");
        var actorId = QqBotJson.ReadOptional(d, "op_member_openid")
            ?? QqBotJson.ReadOptional(d, "openid")
            ?? QqBotJson.ReadOptional(d, "member_openid")
            ?? QqBotJson.ReadOptional(d, "user_openid");

        var isGroup = !string.IsNullOrWhiteSpace(groupId);
        var chat = new ChatRef
        {
            Platform = platform,
            Type = isGroup ? ChatType.Group : ChatType.Private,
            Id = isGroup ? groupId! : actorId ?? "unknown",
        };

        var noticeType = type switch
        {
            "GROUP_MEMBER_ADD" => NoticeType.GroupIncrease,
            "GROUP_MEMBER_REMOVE" => NoticeType.GroupDecrease,
            "FRIEND_ADD" => NoticeType.FriendAdd,
            "GROUP_JOIN_REQUEST" => NoticeType.GroupRequest,

            // GROUP_ADD_ROBOT / GROUP_DEL_ROBOT / FRIEND_DEL / INTERACTION_CREATE …：
            // 既有枚举里没有对应语义位 → Unknown，但 RawType 原样保留（能配、能排查）。
            _ => NoticeType.Unknown,
        };

        var actor = actorId is null ? null : new SenderInfo { UserId = actorId };

        return new IncomingNotice
        {
            Chat = chat,
            OccurredAt = ReadTimestamp(d),
            EventId = QqBotJson.ReadOptional(d, "id"),
            Type = noticeType,
            RawType = type,
            Actor = noticeType is NoticeType.FriendAdd or NoticeType.GroupRequest ? actor : null,
            Target = noticeType is NoticeType.GroupIncrease or NoticeType.GroupDecrease ? actor : null,
        };
    }

    /// <summary>
    /// 平台时间戳（<c>2026-12-12T19:32:27+08:00</c>）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 不要在这里改取 <c>UtcNow</c>：消息与事件的时间必须来自平台，
    /// 网络延迟与补发会让两者差出可观时间（FR-15.1）。取不到才回落当前时间。
    /// </remarks>
    private static DateTimeOffset ReadTimestamp(JsonObject d)
    {
        var raw = QqBotJson.ReadOptional(d, "timestamp");
        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
                ? parsed
                : DateTimeOffset.UtcNow;
    }
}
