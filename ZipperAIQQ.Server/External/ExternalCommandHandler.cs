using System.Text.Json;
using Serilog;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Configuration;

namespace ZipperAIQQ.Server.External;

/// <summary>处理外部应用发来的命令（send / subscribe / ping）。</summary>
public sealed class ExternalCommandHandler
{
    private readonly IMessageChannel _channel;
    private readonly ExternalOptionsService _external;
    private readonly Feedback.OwnerFeedbackService _feedback;
    private readonly ILogger _logger;
    private readonly ServerOptions? _server;
    private readonly IProactiveSendGuard? _proactive;

    public ExternalCommandHandler(
        IMessageChannel channel,
        ExternalOptionsService external,
        Feedback.OwnerFeedbackService feedback,
        ILogger logger,
        ServerOptions? server = null,
        IProactiveSendGuard? proactive = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(external);
        ArgumentNullException.ThrowIfNull(feedback);
        ArgumentNullException.ThrowIfNull(logger);

        _channel = channel;
        _external = external;
        _feedback = feedback;
        _logger = logger;
        _server = server;
        _proactive = proactive;
    }

    public async Task HandleAsync(ExternalSession session, string json, CancellationToken ct)
    {
        if (!ExternalProtocol.TryParse(json, out var document, out var parseError))
        {
            session.Enqueue(ExternalProtocol.Ack(null, false, parseError));
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            // 允许两种形状：扁平 {"type":...} 或 {"type":"cmd","data":{...}}
            var body = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                ? data
                : root;

            if (!ExternalProtocol.TryGetString(root, "type", out var type) || string.IsNullOrWhiteSpace(type))
            {
                session.Enqueue(ExternalProtocol.Ack(null, false, "缺少 type。"));
                return;
            }

            switch (type)
            {
                case "subscribe":
                    var events = new List<string>();
                    if (body.TryGetProperty("events", out var eventsElement) &&
                        eventsElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in eventsElement.EnumerateArray())
                        {
                            var name = item.GetString();
                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                events.Add(name);
                            }
                        }
                    }

                    session.SetSubscriptions(events);
                    session.Enqueue(ExternalProtocol.Ack(null, true));
                    break;

                case "send":
                    await HandleSendAsync(session, body, ct).ConfigureAwait(false);
                    break;

                case "ping":
                    session.Enqueue(ExternalProtocol.Ack(null, true));
                    break;

                default:
                    session.Enqueue(ExternalProtocol.Ack(null, false, $"未知命令：{type}"));
                    break;
            }
        }
    }

    private async Task HandleSendAsync(
        ExternalSession session, JsonElement body, CancellationToken ct)
    {
        var requestId = ExternalProtocol.TryGetString(body, "requestId", out var rid) ? rid : null;

        if (!_external.Current.AllowSend)
        {
            session.Enqueue(ExternalProtocol.Ack(requestId, false, "外部发消息未开启（external.allowSend=false）。"));
            return;
        }

        if (!ExternalProtocol.TryGetString(body, "session", out var sessionId) ||
            string.IsNullOrWhiteSpace(sessionId))
        {
            session.Enqueue(ExternalProtocol.Ack(
                requestId, false, "session 不能为空（qq:p* / qq:g* / qqbot:p* / qqbot:g* / douyin:p*）。"));
            return;
        }

        // 目标平台按**驱动**走（B4 要求 4，B6 之后驱动恒为 official）："没写平台前缀"这种老写法
        // 落到 qqbot，而不是旧 NapCat 的 qq（那个通道已经下线，写了也发不出去）。
        // 前缀本身是白名单（qq / qqbot / douyin 都认），所以 `qqbot:p<openid>` 一直可用 ——
        // 这里改的只是**默认值**与报错文案，不让使用者靠猜。
        if (!SessionRefParser.TryParse(sessionId, DefaultPlatform, out var chat, out var sessionError))
        {
            session.Enqueue(ExternalProtocol.Ack(requestId, false, sessionError ?? "session 格式不对。"));
            return;
        }

        if (!IsAllowed(chat.SessionId))
        {
            session.Enqueue(ExternalProtocol.Ack(requestId, false, $"会话 {chat.SessionId} 不在白名单内。"));
            return;
        }

        if (!ExternalProtocol.TryGetString(body, "text", out var text) || string.IsNullOrWhiteSpace(text))
        {
            session.Enqueue(ExternalProtocol.Ack(requestId, false, "text 不能为空。"));
            return;
        }

        try
        {
            // B4：外部代发是**主动消息**（没有 msg_id，与本进程收到的入站事件无关）。
            // 官方平台要先查开关，否则只能拿到一句 40034105。
            var gate = await CheckProactiveAsync(chat, ct).ConfigureAwait(false);
            if (!gate.Allowed)
            {
                _logger.Warning("外部应用代发被主动消息开关拦下：{Session}（{Reason}）", chat.SessionId, gate.Reason);
                session.Enqueue(ExternalProtocol.Ack(requestId, false, gate.Reason));
                return;
            }

            await _channel.SendAsync(new OutgoingMessage
            {
                Chat = chat,
                Segments = [new TextSegment(text)],
            }, ct).ConfigureAwait(false);

            _logger.Information("外部应用已发送消息：{Session}", chat.SessionId);
            session.Enqueue(ExternalProtocol.Ack(requestId, true));

            await _feedback.NotifyExternalAsync(chat, text, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "外部应用发送失败：{Session}", chat.SessionId);
            session.Enqueue(ExternalProtocol.Ack(requestId, false, ProactiveFailureText.Explain(ex)));
        }
    }

    /// <summary>
    /// 解析会话时用的**默认平台**：<c>qq.driver=official → qqbot</c>（B6 之后的唯一路径），
    /// 归档驱动 <c>napcat</c> 下回落到通道自己的平台（取回归档代码时才可能发生）。
    /// </summary>
    /// <remarks>
    /// 只影响"前缀不在白名单里"或调用方没写前缀的那一小撮输入；常见前缀（qq / qqbot / douyin）
    /// 以自己携带的为准。默认值挑错会让代发悄悄发到另一个平台，所以宁可让它跟驱动走。
    /// </remarks>
    private string DefaultPlatform =>
        _server is { } server && QqDriver.IsOfficial(server.QqDriver)
            ? QqBotChannel.PlatformName
            : _channel.Platform;

    /// <summary>主动消息预检（B4）；没有守卫时一律放行（<c>qq</c> / <c>douyin</c> 与单测）。</summary>
    private async Task<ProactiveSendCheck> CheckProactiveAsync(ChatRef chat, CancellationToken ct)
    {
        if (_proactive is null)
        {
            return ProactiveSendCheck.Ok;
        }

        return await _proactive
            .CheckAsync(chat, SendSemantics.Proactive, ct)
            .ConfigureAwait(false);
    }

    private bool IsAllowed(string sessionId)
    {
        var allowed = _external.Current.AllowedSessions;
        return allowed.Count == 0 || allowed.Any(pattern => Channel.Filtering.ChatFilter.IsMatch(pattern, sessionId));
    }
}
