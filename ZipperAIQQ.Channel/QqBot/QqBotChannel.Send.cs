using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Channel.QqBot;

public sealed partial class QqBotChannel : IMessageChannel, IContactDirectory, IRecoverableChannel, IPlatformRequestedReconnect, IAsyncDisposable
{
    /// <summary>
    /// 发送一条消息。
    /// </summary>
    /// <remarks>
    /// <para>分流规则（同一批片段可能拆成多条消息，因为官方的 <c>msg_type</c> 是互斥的）：</para>
    /// <list type="number">
    ///   <item>有 <see cref="MentionSegment"/>（或文本里已带 @ 标签）→ <c>msg_type=2</c> markdown（@ 只在 md 里生效）；</item>
    ///   <item>有 <see cref="MarkdownSegment"/> → 同样 <c>msg_type=2</c>（G8：纯排版内容也要渲染，
    ///         否则 <c>**状态**</c> 会字面显示星号）；</item>
    ///   <item>纯文本 → <c>msg_type=0</c>（顺带剥掉 @ 标签，纯文本里它是废字符）；</item>
    ///   <item>图片 → 先转存换 <c>file_info</c>，再 <c>msg_type=7</c>（一条一个，文本单独发）。</item>
    /// </list>
    /// <para>
    /// 「被动回复」靠**入站消息 id**（<c>msg_id</c>）+ 递增 <c>msg_seq</c>；
    /// 该会话最近 5 分钟内收到过消息才算被动，否则退化成主动消息（<c>40034105</c> 会如实抛出）。
    /// </para>
    /// </remarks>
    public async Task SendAsync(OutgoingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!string.Equals(message.Chat.Platform, PlatformName, StringComparison.OrdinalIgnoreCase))
        {
            throw new TargetInvalidException(
                PlatformName, $"会话平台是 {message.Chat.Platform}，不是 {PlatformName}");
        }

        if (string.IsNullOrWhiteSpace(message.Chat.Id))
        {
            throw new TargetInvalidException(PlatformName, "会话 ID 为空，无法发送。");
        }

        var isGroup = message.Chat.Type == ChatType.Group;
        var openId = message.Chat.Id;

        var referenceId = message.ReplyToMessageId
            ?? message.Segments.OfType<ReplySegment>().LastOrDefault()?.MessageId;

        var textSegments = message.Segments
            .Where(s => s is TextSegment or MentionSegment or MarkdownSegment)
            .ToList();

        var images = message.Segments.OfType<ImageSegment>().ToList();

        if (textSegments.Count == 0 && images.Count == 0)
        {
            throw new ContentInvalidException(
                PlatformName, $"消息里没有可发送的内容（片段类型：{Describe(message.Segments)}）。");
        }

        var window = TakePassiveWindow(message.Chat.SessionId);

        if (textSegments.Count > 0)
        {
            var asMarkdown = QqBotMessageComposer.HasMarkdown(textSegments)
                || QqBotMessageComposer.HasMention(textSegments)
                || QqBotMessageComposer.HasRawAtTag(textSegments);

            JsonObject body;

            if (asMarkdown)
            {
                var markdown = QqBotMessageComposer.ComposeMarkdown(textSegments);
                if (string.IsNullOrWhiteSpace(markdown))
                {
                    throw new ContentInvalidException(
                        PlatformName, "markdown 内容为空（@ 片段缺少 id，或 markdown 段是空白？）。");
                }

                body = QqBotMessageComposer.MarkdownBody(markdown, window?.MessageId, NextSeq(window));
            }
            else
            {
                var plain = QqBotMessageComposer.ComposePlainText(textSegments);
                if (string.IsNullOrWhiteSpace(plain))
                {
                    throw new ContentInvalidException(PlatformName, "文本内容为空，无法发送。");
                }

                body = QqBotMessageComposer.TextBody(plain, window?.MessageId, NextSeq(window));
            }

            AttachReference(body, referenceId);
            await _api.SendMessageAsync(isGroup, openId, body, ct).ConfigureAwait(false);
        }

        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image.Url))
            {
                // 官方只接受"公网 URL 转存"，FileId 在 qqbot 上没有意义
                throw new ContentInvalidException(
                    PlatformName, "图片缺少可上传的公网 URL（官方平台要求 URL 转存，不支持 file_id）。");
            }

            var fileInfo = await _uploader
                .EnsureFileInfoAsync(isGroup, openId, QqBotMediaUploader.FileTypeImage, image.Url, ct)
                .ConfigureAwait(false);

            var body = QqBotMessageComposer.MediaBody(fileInfo, window?.MessageId, NextSeq(window));
            AttachReference(body, referenceId);

            await _api.SendMessageAsync(isGroup, openId, body, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 挂引用：锚点必须是 <c>REFIDX_…</c>，不是就**跳过引用**（记 Debug）。
    /// </summary>
    /// <remarks>
    /// 以前这里抛裸 <see cref="ArgumentException"/> —— 它不在 <see cref="SendFailureClassifier"/> 的认识范围内，
    /// 会被判成 <c>FailureKind.Unknown</c>，上层既不知道该重试还是该停手。
    /// 引用只是"锦上添花"：挂不上就不挂，正文照发（用户能看到消息，比抛一个没人认识的异常好）。
    /// </remarks>
    private void AttachReference(JsonObject body, string? referenceId)
    {
        if (QqBotMessageComposer.TryAttachReference(body, referenceId))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(referenceId))
        {
            _logger.Debug(
                "引用锚点不是 REFIDX_ 开头（{ReferenceId}），这条消息跳过引用照样发出",
                Truncate(referenceId));
        }
    }

    private PassiveWindow? TakePassiveWindow(string sessionId)
    {
        lock (_passiveGate)
        {
            if (!_passive.TryGetValue(sessionId, out var window))
            {
                return null;
            }

            if (_time.GetUtcNow() - window.SeenAt > PassiveWindowLifetime)
            {
                _passive.Remove(sessionId);
                return null;
            }

            return window;
        }
    }

    private static int NextSeq(PassiveWindow? window)
    {
        if (window is null)
        {
            return 0;
        }

        lock (window)
        {
            window.Seq++;
            return window.Seq;
        }
    }

    private static string Describe(IReadOnlyList<MessageSegment> segments) =>
        segments.Count == 0
            ? "空"
            : string.Join(" / ", segments.Select(s => s.GetType().Name));

    /// <summary>日志里的 id 只留头部（REFIDX 很长，整条打出来只会把日志刷满）。</summary>
    private static string Truncate(string value) =>
        value.Length <= 24 ? value : value[..24] + "…";

    /// <summary>
    /// 一次被动回复窗口：入站消息 id + 已经用掉的 <c>msg_seq</c>。
    /// </summary>
    /// <remarks>
    /// 官方要求「相同 <c>msg_id</c> 的多次回复用递增 <c>msg_seq</c>」；
    /// 相同 <c>(msg_id, msg_seq)</c> 重复发会被去重并回 <c>40054005</c>。
    /// </remarks>
    private sealed class PassiveWindow(string messageId, DateTimeOffset seenAt)
    {
        public string MessageId { get; } = messageId;

        public DateTimeOffset SeenAt { get; } = seenAt;

        public int Seq { get; set; }
    }
}
