using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// 出站报文的拼装（纯函数）。
/// </summary>
/// <remarks>
/// <para>
/// 三条硬规矩，全部来自实测（B0 §3.4）：
/// </para>
/// <list type="number">
///   <item>@ 单个成员**只在 markdown 里解析**：纯文本（<c>msg_type=0</c>）里的
///         <c>&lt;qqbot-at-user …/&gt;</c> 会被当成一串字符发出去 —— 所以降级成纯文本时**必须剥掉**；</item>
///   <item>传了 <c>markdown</c> 时 <c>content</c> 必须为空串；</item>
///   <item>引用回复的锚点是 <c>REFIDX_…</c>（入站的 <c>msg_idx</c> / 自发的 <c>ext_info.ref_idx</c>），
///         **不是**消息 id。</item>
/// </list>
/// </remarks>
public static class QqBotMessageComposer
{
    /// <summary>@ 单个成员的唯一可用写法（<c>id</c> 填 <c>member_openid</c>）。</summary>
    public const string AtTagFormat = "<qqbot-at-user id=\"{0}\" />";

    /// <summary>消息类型：纯文本。</summary>
    public const int MsgTypeText = 0;

    /// <summary>消息类型：markdown。</summary>
    public const int MsgTypeMarkdown = 2;

    /// <summary>消息类型：富媒体（需先换 <c>file_info</c>）。</summary>
    public const int MsgTypeMedia = 7;

    /// <summary>识别已存在的 @ 标签（含不带空格的写法；实测两种都能解析）。</summary>
    private static readonly Regex AtTagPattern = new(
        @"<qqbot-at-user\b[^>]*/>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    /// <summary>文本里是否已有 @ 标签。</summary>
    public static bool ContainsAtTag(string? text) =>
        !string.IsNullOrEmpty(text) && AtTagPattern.IsMatch(text);

    /// <summary>片段里是否有 <see cref="MentionSegment"/>。</summary>
    public static bool HasMention(IReadOnlyList<MessageSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        return segments.Any(s => s is MentionSegment);
    }

    /// <summary>片段里是否已经带着 @ 标签的纯文本（模型自己写的）。</summary>
    public static bool HasRawAtTag(IReadOnlyList<MessageSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        return segments.OfType<TextSegment>().Any(s => ContainsAtTag(s.Text));
    }

    /// <summary>
    /// 剥掉 @ 标签（纯文本降级时用）。
    /// </summary>
    /// <remarks>不剥的话用户会看到一串尖括号 —— 实测纯文本消息里平台不解析这个标签。</remarks>
    public static string StripMentionTags(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : AtTagPattern.Replace(text, string.Empty).Trim();

    /// <summary>拼 markdown：文本原样保留，@ 转成标签。</summary>
    public static string ComposeMarkdown(IReadOnlyList<MessageSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        var builder = new StringBuilder();
        foreach (var segment in segments)
        {
            switch (segment)
            {
                case TextSegment text:
                    builder.Append(text.Text);
                    break;

                case MentionSegment mention when !string.IsNullOrWhiteSpace(mention.UserId):
                    builder.Append(string.Format(
                        CultureInfo.InvariantCulture, AtTagFormat, SanitizeId(mention.UserId)));
                    break;

                default:
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>拼纯文本：只取文本片段，并**剥掉** @ 标签。</summary>
    public static string ComposePlainText(IReadOnlyList<MessageSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        var builder = new StringBuilder();
        foreach (var segment in segments.OfType<TextSegment>())
        {
            builder.Append(segment.Text);
        }

        return StripMentionTags(builder.ToString());
    }

    /// <summary>纯文本消息体。</summary>
    public static JsonObject TextBody(string content, string? passiveMessageId, int msgSeq)
    {
        var body = new JsonObject
        {
            ["msg_type"] = MsgTypeText,
            ["content"] = content,
        };

        ApplyPassive(body, passiveMessageId, msgSeq);
        return body;
    }

    /// <summary>markdown 消息体（<c>content</c> 必须为空串）。</summary>
    public static JsonObject MarkdownBody(string markdown, string? passiveMessageId, int msgSeq)
    {
        var body = new JsonObject
        {
            ["msg_type"] = MsgTypeMarkdown,
            ["content"] = string.Empty,
            ["markdown"] = new JsonObject { ["content"] = markdown },
        };

        ApplyPassive(body, passiveMessageId, msgSeq);
        return body;
    }

    /// <summary>富媒体消息体（<c>file_info</c> 来自上传接口）。</summary>
    public static JsonObject MediaBody(string fileInfo, string? passiveMessageId, int msgSeq)
    {
        var body = new JsonObject
        {
            ["msg_type"] = MsgTypeMedia,
            ["media"] = new JsonObject { ["file_info"] = fileInfo },
        };

        ApplyPassive(body, passiveMessageId, msgSeq);
        return body;
    }

    /// <summary>上传接口的请求体（<c>srv_send_msg=false</c> = 只换 <c>file_info</c>，不立即发）。</summary>
    public static JsonObject UploadFileBody(int fileType, string url, bool srvSendMsg = false) =>
        new()
        {
            ["file_type"] = fileType,
            ["url"] = url,
            ["srv_send_msg"] = srvSendMsg,
        };

    /// <summary>
    /// 挂引用。
    /// </summary>
    /// <param name="body">消息体。</param>
    /// <param name="referenceId">
    /// <c>REFIDX_…</c> —— 入站取 <c>message_scene.ext</c> 的 <c>msg_idx</c>，
    /// 自发消息取响应里的 <c>ext_info.ref_idx</c>。**传消息 id 会静默不显示引用**。
    /// </param>
    public static void WithReference(JsonObject body, string? referenceId)
    {
        ArgumentNullException.ThrowIfNull(body);

        if (string.IsNullOrWhiteSpace(referenceId))
        {
            return;
        }

        if (!referenceId.StartsWith("REFIDX_", StringComparison.Ordinal))
        {
            // 不静默改：这是"引用不显示"最隐蔽的一种成因，宁可让调用方看见
            throw new ArgumentException(
                $"引用锚点必须是 REFIDX_ 开头的 msg_idx / ref_idx，实际是 {TrimForLog(referenceId)}",
                nameof(referenceId));
        }

        body["message_reference"] = new JsonObject { ["message_id"] = referenceId };
    }

    private static void ApplyPassive(JsonObject body, string? passiveMessageId, int msgSeq)
    {
        if (string.IsNullOrWhiteSpace(passiveMessageId))
        {
            return; // 没有 msg_id = 主动消息
        }

        body["msg_id"] = passiveMessageId;
        body["msg_seq"] = msgSeq <= 0 ? 1 : msgSeq;
    }

    /// <summary>id 里出现引号会把标签打断，直接去掉（openid 是十六进制串，不会有引号）。</summary>
    private static string SanitizeId(string id) =>
        id.Replace("\"", string.Empty, StringComparison.Ordinal)
          .Replace("<", string.Empty, StringComparison.Ordinal)
          .Replace(">", string.Empty, StringComparison.Ordinal);

    private static string TrimForLog(string value) =>
        value.Length <= 24 ? value : value[..24] + "…";
}
