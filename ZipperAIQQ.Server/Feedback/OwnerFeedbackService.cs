using Serilog;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Settings;

using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Server.Alerts;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Config;
namespace ZipperAIQQ.Server.Feedback;

/// <summary>
/// 主人反馈（问题记录 03 #4）：指定类型的通知 → 主动发到主人私聊 / 指定会话。
/// </summary>
/// <remarks>
/// <para>
/// 与 <c>notice.reply:*</c> 解耦：那个开关决定"要不要在通知发生的会话里说话"，
/// 这个决定"要不要把事件抄送给主人"。
/// </para>
/// <para>
/// 撤回会按 <c>RelatedMessageId</c> 去库里取原消息，把内容一起带上。
/// </para>
/// </remarks>
public sealed class OwnerFeedbackService
{
    /// <summary>旧键（单平台时代）：只读回退，新写一律写平台键。</summary>
    public const string LegacyEnabledKey = "feedback.enabled";
    public const string LegacyTypesKey = "feedback.types";
    public const string LegacyTargetKey = "feedback.target";

    /// <summary>平台键：<c>feedback.{platform}.enabled</c> 等。</summary>
    public static string EnabledKey(string platform) => $"feedback.{platform}.enabled";

    public static string TypesKey(string platform) => $"feedback.{platform}.types";

    public static string TargetKey(string platform) => $"feedback.{platform}.target";

    /// <summary>
    /// 默认订阅的通知类型（Q-5 已定，2026-12-12）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不再是 <c>MessageRecalled</c></b>：官方平台**没有撤回事件** ——
    /// <c>DELETE /v2/messages</c> 返回 200，但 12 秒内**零事件**（B0 实测 P-10），
    /// 也就是说"撤回"这类反馈在官方通道上永远不会被触发。
    /// </para>
    /// <para>
    /// 换成三类**官方确实会推**的通知：入群（<c>GROUP_MEMBER_ADD</c>）、
    /// 退群（<c>GROUP_MEMBER_REMOVE</c>）、加群申请（<c>GROUP_JOIN_REQUEST</c>）——
    /// 映射见 <c>QqBotEventMapper</c> 的 notice 分支。枚举名与 <see cref="NoticeType"/> 一致。
    /// </para>
    /// <para>
    /// ⚠️ <b>旧配置保留</b>：已经写成 <c>feedback.{platform}.types = MessageRecalled</c>（或旧键
    /// <c>feedback.types</c>）的部署**照旧读得出来**，只是它在官方通道上**永远不会触发**。
    /// 这里只改"没写过的人"的默认值 —— 静默改写别人的配置是更坏的事。
    /// </para>
    /// </remarks>
    public const string DefaultTypes = "GroupIncrease,GroupDecrease,GroupRequest";

    /// <summary>伪类型：外部接口发出的消息（不是 <see cref="NoticeType"/>）。</summary>
    public const string ExternalMessageType = "ExternalMessage";

    private readonly IRuntimeSettingsStore _settings;
    private readonly IMessageStore _messages;
    private readonly IMessageChannel _channel;
    private readonly ILogger _logger;
    private readonly IAlertSink? _alerts;
    private readonly IProactiveSendGuard? _proactive;

    public OwnerFeedbackService(
        IRuntimeSettingsStore settings,
        IMessageStore messages,
        IMessageChannel channel,
        ILogger logger,
        IAlertSink? alerts = null,
        IProactiveSendGuard? proactive = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _messages = messages;
        _channel = channel;
        _logger = logger;
        _alerts = alerts;
        _proactive = proactive;
    }

    public async Task HandleAsync(IncomingNotice notice, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notice);

        var platform = AccessKeys.Normalize(notice.Chat.Platform);

        if (!await IsEnabledAsync(platform, ct).ConfigureAwait(false))
        {
            return;
        }

        var types = await GetTypesAsync(platform, ct).ConfigureAwait(false);
        if (!types.Contains(notice.Type.ToString()))
        {
            return;
        }

        // 主人按平台取（S3-C）：抖音的通知要发给抖音的主人，不是 QQ 的主人
        var ownerId = await AccessSettings.GetOwnerAsync(_settings, platform, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            _logger.Warning("主人反馈：{Platform} 平台还没有设置主人，跳过", platform);
            return;
        }

        // 防自激：主人自己撤回 / 自己触发的事件不转发
        if (string.Equals(notice.Actor?.UserId, ownerId, StringComparison.Ordinal))
        {
            return;
        }

        var chat = await ResolveTargetAsync(platform, ownerId, ct).ConfigureAwait(false);

        // B4：反馈是**主动消息**（与"刚刚有人在当前会话说话"无关）。官方平台开关关着时
        // 先拦下并说清原因 —— 这条失败也要进降级链（否则主人以为"没人通知我"）。
        var gate = await CheckProactiveAsync(chat, ct).ConfigureAwait(false);
        if (!gate.Allowed)
        {
            _logger.Warning("主人反馈未发送（主动消息被拦）：{Type} → {Reason}", notice.Type, gate.Reason);
            await RaiseFeedbackAlertAsync(
                    platform, $"⚠️ 主人反馈没有发出（{notice.Type}）：{gate.Reason}", ct)
                .ConfigureAwait(false);
            return;
        }

        StoredMessage? original = null;
        if (notice.Type == NoticeType.MessageRecalled &&
            !string.IsNullOrWhiteSpace(notice.RelatedMessageId))
        {
            try
            {
                original = await _messages
                    .FindByMessageIdAsync(notice.Chat.SessionId, notice.RelatedMessageId, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "主人反馈：查撤回原消息失败（{MessageId}）", notice.RelatedMessageId);
            }
        }

        var text = FeedbackTextBuilder.Build(notice, original, _channel.SelfId);

        try
        {
            await _channel.SendAsync(new OutgoingMessage
            {
                Chat = chat,
                Segments = [new TextSegment(text)],
            }, ct).ConfigureAwait(false);

            _logger.Information(
                "主人反馈已发送：{Type} → {Session}（含原文={HasOriginal}）",
                notice.Type, chat.SessionId, original is not null);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "主人反馈发送失败：{Type} → {Session}", notice.Type, chat.SessionId);

            // 反馈没送到 = 主人该知道的事没送到；交给降级链再试一次（D-5）
            await RaiseFeedbackAlertAsync(
                platform,
                $"⚠️ 主人反馈发送失败（{notice.Type} → {chat.SessionId}）：{ProactiveFailureText.Explain(ex)}",
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>外部接口发消息后的反馈（伪类型 <see cref="ExternalMessageType"/>）。</summary>
    public async Task NotifyExternalAsync(ChatRef chat, string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var platform = AccessKeys.Normalize(chat.Platform);

        if (!await IsEnabledAsync(platform, ct).ConfigureAwait(false))
        {
            return;
        }

        var types = await GetTypesAsync(platform, ct).ConfigureAwait(false);
        if (!types.Contains(ExternalMessageType))
        {
            return;
        }

        // 外部接口消息：主人取该会话所属平台（S3-C）
        var ownerId = await AccessSettings.GetOwnerAsync(_settings, platform, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return;
        }

        var target = await ResolveTargetAsync(platform, ownerId, ct).ConfigureAwait(false);

        var gate = await CheckProactiveAsync(target, ct).ConfigureAwait(false);
        if (!gate.Allowed)
        {
            _logger.Warning("主人反馈未发送（主动消息被拦）：ExternalMessage → {Reason}", gate.Reason);
            return;
        }

        try
        {
            await _channel.SendAsync(new OutgoingMessage
            {
                Chat = target,
                Segments = [new TextSegment($"[外部接口] {chat.SessionId}：{text}")],
            }, ct).ConfigureAwait(false);

            _logger.Information("主人反馈已发送：ExternalMessage → {Session}", target.SessionId);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "主人反馈发送失败：ExternalMessage");
        }
    }

    /// <summary>主动消息预检（B4）；没有守卫时一律放行（<c>qq</c> / <c>douyin</c> 与单测）。</summary>
    private async Task<ProactiveSendCheck> CheckProactiveAsync(ChatRef target, CancellationToken ct)
    {
        if (_proactive is null)
        {
            return ProactiveSendCheck.Ok;
        }

        return await _proactive
            .CheckAsync(target, SendSemantics.Proactive, ct)
            .ConfigureAwait(false);
    }

    /// <summary>反馈相关的告警统一从这里出（失败也走降级链，D-5）。</summary>
    private async Task RaiseFeedbackAlertAsync(string platform, string text, CancellationToken ct)
    {
        if (_alerts is null)
        {
            return;
        }

        await _alerts.RaiseAsync(
            new AlertMessage(AlertKind.OwnerFeedbackFailed, platform, text, BeijingTime.Now), ct)
            .ConfigureAwait(false);
    }

    public async Task<bool> IsEnabledAsync(string platform, CancellationToken ct = default)
    {
        var value = await ReadWithLegacyAsync(
            EnabledKey(platform), LegacyEnabledKey, platform, ct).ConfigureAwait(false);

        return SettingsValue.IsTrue(value);
    }

    public async Task<IReadOnlySet<string>> GetTypesAsync(string platform, CancellationToken ct = default)
    {
        var raw = await ReadWithLegacyAsync(
            TypesKey(platform), LegacyTypesKey, platform, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = DefaultTypes;
        }

        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            types.Add(item);
        }

        return types;
    }

    /// <summary>新键存在（含空串）就用新键；只有没写过才回退旧键（仅 qq）。</summary>
    private async Task<string?> ReadWithLegacyAsync(
        string key, string legacyKey, string platform, CancellationToken ct)
    {
        var value = await _settings.GetAsync(key, ct).ConfigureAwait(false);
        if (value is not null)
        {
            return value;
        }

        return AccessKeys.HasLegacyKeys(platform)
            ? await _settings.GetAsync(legacyKey, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>反馈发送目标：优先用配置的会话（须属于同一平台），否则该平台的主人私聊。</summary>
    private async Task<ChatRef> ResolveTargetAsync(string platform, string ownerId, CancellationToken ct)
    {
        var configured = await ReadWithLegacyAsync(
            TargetKey(platform), LegacyTargetKey, platform, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(configured) &&
            SessionRefParser.TryParse(configured, platform, out var parsed, out _) &&
            string.Equals(parsed.Platform, platform, StringComparison.OrdinalIgnoreCase))
        {
            return parsed;
        }

        return new ChatRef
        {
            Platform = platform,
            Type = ChatType.Private,
            Id = ownerId,
        };
    }
}
