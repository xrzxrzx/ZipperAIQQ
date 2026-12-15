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
    // ─────────────────────────── 内部 ───────────────────────────

    /// <summary>
    /// 最近一次断开是不是平台要求重连（<c>op=7</c>）—— 粘性：连接恢复后仍保留结论，
    /// 直到下一次断开重新判定。看护循环在恢复之后才来问，所以不能是瞬时值。
    /// </summary>
    private volatile bool _lastDisconnectWasPlatformRequested;

    /// <inheritdoc />
    public bool LastDisconnectWasPlatformRequested => _lastDisconnectWasPlatformRequested;

    private async Task GatewayLoopAsync(CancellationToken ct)
    {
        var policy = ReconnectPolicy.Default;
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            // 平台 op=7 是正常会话轮换：结束旧连接后直接重连，不进入失败退避。
            // 意外断开与连接异常仍按 attempt++ + DelayFor(attempt) 退避。
            var reconnectRequested = false;

            try
            {
                await ConnectOnceAsync(ct).ConfigureAwait(false);

                attempt = 0;

                _logger.Information(
                    "QQ 官方通道已连接（{Platform}，自报 {SelfId}）", PlatformName, _selfId ?? "未知");

                // 接收由传输层自己的循环负责；这里只等它结束
                await _transport.Completion.WaitAsync(ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    break;
                }

                reconnectRequested = _gateway.WasReconnectRequested;
                _lastDisconnectWasPlatformRequested = reconnectRequested;
                if (reconnectRequested)
                {
                    // 平台会话轮换（op=7）：正常事件，不是故障
                    _logger.Information("平台要求重连，网关连接已结束，立即重连（不走退避）");
                }
                else
                {
                    _logger.Warning("QQ 官方网关连接意外结束，准备退避重连");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _lastDisconnectWasPlatformRequested = false;
                _logger.Error(ex, "QQ 官方网关连接失败（第 {Attempt} 次）", attempt + 1);
            }
            finally
            {
                await _gateway.StopAsync().ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (reconnectRequested)
            {
                continue;
            }

            attempt++;

            try
            {
                await Task.Delay(policy.DelayFor(attempt), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        var uri = await ResolveWebSocketUrlAsync(ct).ConfigureAwait(false);

        if (_transport is IResettableTransport resettable)
        {
            await resettable.ResetAsync(ct).ConfigureAwait(false);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.ConnectTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        await _gateway.ConnectAsync(uri, linked.Token).ConfigureAwait(false);
    }

    private async Task<Uri> ResolveWebSocketUrlAsync(CancellationToken ct)
    {
        var raw = _options.WebSocketUrl;

        if (string.IsNullOrWhiteSpace(raw))
        {
            var gateway = await _api.GetGatewayAsync(ct).ConfigureAwait(false);
            raw = gateway.Url;

            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ChannelUnavailableException(
                    PlatformName, "GET /gateway/bot 没有返回 url，且 qqbot.wsUrl 也没配。");
            }

            _logger.Information("网关地址取自 /gateway/bot：{Url}", raw);
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss"))
        {
            throw new ChannelUnavailableException(PlatformName, $"网关地址不是 ws/wss：{raw}");
        }

        return uri;
    }

    private void OnReady(string selfId)
    {
        if (string.Equals(_selfId, selfId, StringComparison.Ordinal))
        {
            return;
        }

        _selfId = selfId;
        _logger.Information("QQ 官方机器人已就绪：{SelfId}", selfId);
        SelfIdChanged?.Invoke(selfId);
    }

    private void OnDispatch(string type, JsonObject data)
    {
        var groupId = QqBotJson.ReadOptional(data, "group_openid")
            ?? QqBotJson.ReadOptional(data, "group_id");

        string? groupSelfOpenId = null;
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            _selfMemberOpenIds.TryGetValue(groupId, out groupSelfOpenId);
        }

        // ⚠️ P0-1（修过的坑，别改回去）：入站 @ 判定用的 id **恒为 _selfId**（READY 的 user.id），
        //    绝不能在有 bot_state 缓存时换成 member_openid：
        //    · 编排层比对的是 Router.ResolveSelfId → _channel.SelfIdFor("qqbot") → 本类的 SelfId；
        //    · GROUP_AT_MESSAGE_CREATE 这个**事件类型本身**就代表"在群里 @ 了我"，
        //      所以这里只需要一个与 selfId 同源的标记，不需要真的去解出"谁被 @"；
        //    · member_openid（32 位 hex）≠ user.id（17 位十进制），一旦换用，
        //      该群第一次被主动推送（定时任务/告警/邮件都会走 GetBotStateAsync 缓存）之后，
        //      MentionSegment.UserId ≠ selfId → mention 模式不回、/status /help 全部静默失效。
        //    两个 id 的分工见 SelfId 的注释：入站判定用 user.id，出站 @ 用 member_openid。
        var evt = QqBotEventMapper.MapDispatch(
            type, data, PlatformName, _selfId);

        if (evt is null)
        {
            return;
        }

        // 更硬的一道自激判据：作者就是机器人在该群的 member_openid（实测平台不推自己的消息，
        // 但"不推"是观察不是契约）。没有 bot_state 时拿不到这个值，就只靠 author.bot 判。
        if (evt is IncomingMessage message
            && !string.IsNullOrWhiteSpace(groupSelfOpenId)
            && string.Equals(message.Sender.UserId, groupSelfOpenId, StringComparison.Ordinal))
        {
            _logger.Debug("丢弃自激消息（作者是机器人在该群的身份）");
            return;
        }

        if (evt is IncomingMessage incoming && IsDuplicate(incoming))
        {
            return;
        }

        if (evt is IncomingMessage accepted && !string.IsNullOrWhiteSpace(accepted.EventId))
        {
            RememberPassive(accepted.Chat.SessionId, accepted.EventId!);
        }

        if (!_queue.Writer.TryWrite(evt))
        {
            _logger.Warning("QQ 官方通道的入站队列已关闭，丢弃一条 {Type} 事件", type);
        }
    }

    private bool IsDuplicate(IncomingMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.EventId))
        {
            return false;
        }

        lock (_dedupeGate)
        {
            if (!_seen.Add(message.EventId!))
            {
                return true;
            }

            _seenOrder.Enqueue(message.EventId!);
            while (_seenOrder.Count > DedupeCapacity)
            {
                _seen.Remove(_seenOrder.Dequeue());
            }

            return false;
        }
    }

    private void RememberPassive(string sessionId, string messageId)
    {
        lock (_passiveGate)
        {
            _passive[sessionId] = new PassiveWindow(messageId, _time.GetUtcNow());

            if (_passive.Count > DedupeCapacity)
            {
                var now = _time.GetUtcNow();
                foreach (var (key, window) in _passive)
                {
                    if (now - window.SeenAt > PassiveWindowLifetime)
                    {
                        _passive.Remove(key);
                    }
                }
            }
        }
    }
}
