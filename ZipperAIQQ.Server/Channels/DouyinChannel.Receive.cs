using Serilog;
using ZipperAIQQ.Channel.Audio;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Server.Channels;

public sealed partial class DouyinChannel
{
    // ─────────────────────────── 接收 ───────────────────────────

    /// <summary>一条连接的接收循环：解析帧 → 分发（hello / inbound / ack / result）。</summary>
    private async Task RunReceiveLoopAsync(IDouyinConnection connection, CancellationToken ct)
    {
        try
        {
            await foreach (var json in connection.ReceiveAsync(ct).ConfigureAwait(false))
            {
                // 只认「当前连接」的帧：被替换 / 被拒绝的旧连接在收尾期仍可能把已入队的帧吐出来
                // （`WsDouyinTransport.CloseAsync` 里的 TryComplete 只是"不再写"，不清理队列）。
                if (!ReferenceEquals(Volatile.Read(ref _connection), connection))
                {
                    _logger.Debug("丢弃非当前连接的帧（旧连接收尾期）");
                    continue;
                }

                await HandleFrameAsync(json, connection, ct).ConfigureAwait(false);
            }

            _logger.Information("抖音连接已关闭（sidecar 断开），等待重连");
        }
        catch (OperationCanceledException)
        {
            // 换连接 / 停服：正常路径
        }
        catch (Exception ex)
        {
            // 一条连接坏掉不影响别的平台（验收 7），也不影响本通道等待重连
            _logger.Warning(ex, "抖音连接接收失败，等待 sidecar 重连");
        }
        finally
        {
            // 只有「当前连接」才有资格把自己清掉：重连时旧循环晚退出不能把新连接抹了
            if (ReferenceEquals(Volatile.Read(ref _connection), connection))
            {
                _connection = null;
                // 断线也要把「这一任握过手」的记忆清掉：否则下一次连上来但**不发 hello** 的连接，
                // 会借着上一任的 driver 通过入站闸门（审查 T-3）。
                _driver = null;
                _browserState = null;
            }
        }
    }

    /// <summary>处理一帧；**未知类型 / 畸形帧只记日志，绝不抛出**。</summary>
    private async Task HandleFrameAsync(string json, IDouyinConnection connection, CancellationToken ct)
    {
        if (!DouyinProtocol.TryParseFrame(json, out var frame, out var error) || frame is null)
        {
            // 解不开的帧也证明对端在发东西（网络/编码问题 ≠ 静默），先刷新活性再记日志
            TouchLastFrame();
            _logger.Warning("抖音帧解析失败：{Reason}", error);
            return;
        }

        // ── 活性证据（BUG-11）─────────────────────────────────────────────
        // 只有**入站**帧算：服务端每 25 秒发出去的心跳自证不了什么，
        // 而 sidecar 回过来的 ping/pong 是「那个进程还活着」，浏览器崩了照样在发。
        // browser.state（每 60 秒）与入站消息、login.state 之类才是真证据。
        if (!IsLinkKeepAlive(frame.Type))
        {
            TouchLastFrame();
        }

        switch (frame.Type)
        {
            case DouyinFrameTypes.LoginQr:
            {
                var qr = DouyinProtocol.ParseLoginQr(frame.Data);
                if (qr is null)
                {
                    _logger.Debug("抖音 login.qr 帧体为空，忽略");
                    break;
                }

                _loginQrBase64 = qr.QrCodeBase64;
                _loginQrAt = DateTimeOffset.UtcNow;
                _loginState = DouyinLoginState.WaitingQr;
                _logger.Information("收到抖音登录二维码（长度 {Length}），等待扫码", qr.QrCodeBase64.Length);
                break;
            }

            case DouyinFrameTypes.LoginState:
            {
                var state = DouyinProtocol.ParseLoginState(frame.Data);
                if (state is null)
                {
                    _logger.Debug("抖音 login.state 帧体为空，忽略");
                    break;
                }

                _loginState = state.State;
                _loginMessage = state.Message;

                if (state.State == DouyinLoginState.Online)
                {
                    // 登录成功：二维码与挑战都失效，清掉避免界面还挂着旧码 / 旧弹窗
                    _loginQrBase64 = null;
                    _loginQrAt = null;
                    _challenge = null;
                    UpdateSelfId(state.SelfId);
                    _logger.Information("抖音登录成功：{Nickname}（selfId={SelfId}）", state.Nickname, state.SelfId);
                }
                else if (state.State == DouyinLoginState.LoggedOut)
                {
                    _loginQrBase64 = null;
                    _loginQrAt = null;
                    _challenge = null;
                    ClearSelfId();
                    _logger.Information("抖音已退出登录（sidecar 仍在运行）");
                }
                else if (state.State == DouyinLoginState.Error)
                {
                    _logger.Warning("抖音登录出错：{Message}", state.Message);
                }

                break;
            }

            case DouyinFrameTypes.LoginChallenge:
            {
                var challenge = DouyinProtocol.ParseChallenge(frame.Data);
                if (challenge is null)
                {
                    _logger.Warning("抖音 login.challenge 帧体缺 kind 或类型不认识，已忽略（交回人工）");
                    break;
                }

                _challenge = challenge;
                _logger.Information(
                    "抖音登录需要人工介入：kind={Kind} 提示={Hint}",
                    challenge.Kind,
                    challenge.Hint ?? "-");
                break;
            }

            case DouyinFrameTypes.BrowserState:
            {
                var state = DouyinProtocol.ParseBrowserState(frame.Data);
                if (state is null)
                {
                    _logger.Debug("抖音 browser.state 帧体缺 page，已忽略");
                    break;
                }

                var previous = _browserState;
                _browserState = state;

                // 只在"状态变了"时打 Info，其余时候 Debug（这个帧每 15 分钟就会来一次）
                if (!string.Equals(previous?.Page, state.Page, StringComparison.Ordinal))
                {
                    _logger.Information(
                        "抖音浏览器状态：{Page}（内存 {MemoryMb}MB，上次动作：{Action}）{Note}",
                        state.Page,
                        state.MemoryMb,
                        state.LastAction ?? "-",
                        string.IsNullOrWhiteSpace(state.Note) ? string.Empty : $"；{state.Note}");
                }
                else
                {
                    _logger.Debug("抖音浏览器体征：{Page} / {MemoryMb}MB", state.Page, state.MemoryMb);
                }

                break;
            }

            case DouyinFrameTypes.Hello:
            {
                var hello = DouyinProtocol.ParseHello(frame.Data);
                if (hello is null)
                {
                    _logger.Warning("抖音 hello 帧体为空，忽略");
                    break;
                }

                // 驱动闸门（实施方案 B1）：两个 sidecar 共用同一套帧，靠自报 driver 区分。
                // 不匹配就**拒掉这条连接**（不是只记日志）：否则旧 sidecar 连上来会把新 sidecar 顶掉，
                // 表现成"刚切过去就又开始 10509"。老 sidecar 不带 driver → 按 im 处理。
                var announced = DouyinDriver.Normalize(hello.Driver) ?? DouyinDriver.Im;
                var expected = DouyinDriver.Normalize(_options.Driver) ?? DouyinDriver.Im;

                if (!string.Equals(announced, expected, StringComparison.Ordinal))
                {
                    var count = Interlocked.Increment(ref _driverRejectCount);
                    _driverRejectNote =
                        $"已拒绝 {announced} 底座的 sidecar（自报 driver={announced}，当前 douyin.driver={expected}；累计 {count} 次）";
                    _logger.Warning(
                        "拒绝抖音 sidecar：自报驱动 {Announced}，当前配置 {Expected}（peer={Peer}）；" +
                        "要切换底座请改 douyin.driver",
                        announced,
                        expected,
                        _transportPeer ?? "unknown");

                    await RejectConnectionAsync(connection).ConfigureAwait(false);
                    return;
                }

                _driver = announced;
                _driverRejectNote = null;
                Interlocked.Exchange(ref _driverRejectCount, 0);
                _logger.Information("抖音 sidecar 驱动已确认：{Driver}（peer={Peer}）", announced, _transportPeer ?? "unknown");

                if (hello.Version is { Length: > 0 } version
                    && !string.Equals(version, DouyinProtocol.Version, StringComparison.Ordinal))
                {
                    _logger.Warning(
                        "抖音 sidecar 协议版本为 {Version}，Server 期望 {Expected}，仍按兼容模式继续",
                        version,
                        DouyinProtocol.Version);
                }

                UpdateSelfId(hello.SelfId);
                break;
            }

            case DouyinFrameTypes.Inbound:
            {
                // 没过驱动闸门（还没握手 / 已因驱动不符被拒）的连接，一律不许投递入站：
                // 否则"闸门"只挡住了出站，冒名的 sidecar 抢在 hello 之前发一帧就能进模型（审查 N-6）。
                // 运行时开关（S3-F 补）同理：停用时直接丢，不进库、不进模型。
                if (!IsInboundEventAllowed("入站"))
                {
                    break;
                }

                var message = DouyinProtocol.ParseInbound(frame.Data, PlatformName);
                if (message is null)
                {
                    // stranger（设计 §4.1 明确丢弃）与畸形帧都走这里：Debug 级别，不刷屏
                    _logger.Debug("抖音入站帧未映射（陌生人盒 / 缺字段 / 未知形状），已丢弃");
                    break;
                }

                // 语音补文字（FR-1.5 / BUG-03）：在**投递之前**做完，上层只读 RecordSegment.Text。
                // 转写失败不丢消息、不抛异常（见 TranscribeVoiceAsync 的约定）。
                message = await TranscribeVoiceAsync(message, ct).ConfigureAwait(false);

                // H-5：名单判定上移到路由层；通道一律投递，路由负责留档与"是否处理"。
                await _inbox.Writer.WriteAsync(message, ct).ConfigureAwait(false);
                break;
            }

            case DouyinFrameTypes.CommentNotice:
            {
                // 与 inbound 同一道闸门（BUG-07）：没握手 / 接入停用时一律丢 ——
                // 通知能落地就意味着"别人的话被写进库"，闸门不能只管消息。
                if (!IsInboundEventAllowed("评论通知"))
                {
                    break;
                }

                var notice = DouyinProtocol.ParseCommentNotice(frame.Data);
                if (notice is null)
                {
                    _logger.Debug("抖音 comment.notice 帧体缺 commentId / itemId，已丢弃");
                    break;
                }

                // 关着的时候只留 debug 痕迹：能看出"帧确实到了"，但不占库、不进通知流
                if (!_options.Comment.NoticeEnabled)
                {
                    _logger.Debug(
                        "抖音收到评论通知但未开启记录（douyin.commentNoticeEnabled）：kind={Kind} 评论={CommentId} 作品={ItemId} 正文={Text}",
                        notice.Kind,
                        notice.CommentId,
                        notice.ItemId,
                        Truncate(notice.Text, 60));
                    break;
                }

                // 一律记一条可读日志：谁、在哪条作品、说了什么（正文截断，不落全文）
                _logger.Information(
                    "抖音评论通知：kind={Kind} 作品={ItemId} 评论={CommentId} 来自={Who}（{FromUid}）正文={Text}",
                    notice.Kind,
                    notice.ItemId,
                    notice.CommentId,
                    notice.FromNickname ?? "-",
                    notice.FromUid ?? "-",
                    Truncate(notice.Text, 60));

                // 发布成通知事件（与 QQ 通道同一个入口：写 _inbox，由路由层落库 + 按开关响应）
                await _inbox.Writer.WriteAsync(CreateCommentNotice(notice), ct).ConfigureAwait(false);

                // 是否把 @ 当成一条入站消息投给 Agent：**两道关都要开**（见 DouyinCommentOptions 的注释）
                if (!_options.Comment.NoticeAutoReplyEnabled)
                {
                    break;
                }

                if (!_options.Comment.WriteEnabled)
                {
                    // 说清"为什么没回"：只开投递不开写，用户看到的会是"有记录但不回"，得能在日志里找到原因
                    _logger.Warning(
                        "抖音评论通知不自动回：已开 douyin.commentNoticeAutoReplyEnabled，但 douyin.commentWriteEnabled 关着（写闸门未开）；评论={CommentId} 作品={ItemId}",
                        notice.CommentId,
                        notice.ItemId);
                    break;
                }

                await _inbox.Writer.WriteAsync(CreateCommentMentionMessage(notice), ct).ConfigureAwait(false);
                break;
            }

            case DouyinFrameTypes.Ack:
            {
                var ack = DouyinProtocol.ParseAck(frame.Data);
                if (ack?.RequestId is not { } requestId)
                {
                    _logger.Warning("抖音 ack 帧缺少 requestId，无法配对");
                    break;
                }

                if (_pendingAcks.TryRemove(requestId, out var completion))
                {
                    completion.TrySetResult(ack);
                }
                else
                {
                    // 超时后迟到的 ack：属于正常竞态，Debug 就够
                    _logger.Debug("收到无人等待的抖音 ack（{RequestId}），已忽略", requestId);
                }

                break;
            }

            case DouyinFrameTypes.Result:
            {
                var result = DouyinProtocol.ParseResult(frame.Data);
                if (result?.RequestId is not { } requestId)
                {
                    _logger.Warning("抖音 result 帧缺少 requestId，无法配对");
                    break;
                }

                if (_pendingResults.TryRemove(requestId, out var completion))
                {
                    completion.TrySetResult(result);
                }
                else
                {
                    _logger.Debug("收到无人等待的抖音 result（{RequestId}），已忽略", requestId);
                }

                break;
            }

            case DouyinFrameTypes.Pong:
                break;

            default:
                _logger.Debug("未知抖音帧类型 {Type}，已忽略", frame.Type);
                break;
        }
    }

    /// <summary>
    /// 入站语音补文字（FR-1.5）：把只有 URL 的 <see cref="RecordSegment"/> 换成带转写文本的形式。
    /// </summary>
    /// <remarks>
    /// <para>
    /// **为什么在通道层**：转写是平台能力，上层只读 <see cref="RecordSegment.Text"/>
    /// （FR-1.5 验收口径：模型侧不出现任何语音分支）。
    /// </para>
    /// <para>
    /// **失败不许吞消息**：转写抛异常 / 超时 / 返回 <c>null</c> 时，消息照旧投递，
    /// 只是把 <see cref="RecordSegment.Text"/> 留 <c>null</c> 并置
    /// <see cref="RecordSegment.TranscriptionFailed"/> = <c>true</c> ——
    /// 「没试」与「试了没拿到」对模型的下一步是两件事（后者该追问一句）。
    /// </para>
    /// <para>
    /// 没有转写器 / 转写器不可用（没 key、熔断中）时**原样返回**，与加这个能力之前的行为一致。
    /// </para>
    /// </remarks>
    private async Task<IncomingMessage> TranscribeVoiceAsync(IncomingMessage message, CancellationToken ct)
    {
        if (_speech is not { IsAvailable: true } speech)
        {
            return message;
        }

        // 只有「有地址但没文本」的语音段需要动；一条消息里通常只有一段
        if (!message.Segments.Any(static segment => segment is RecordSegment { Text: null, Url: { Length: > 0 } }))
        {
            return message;
        }

        var segments = message.Segments.ToArray();
        for (var index = 0; index < segments.Length; index++)
        {
            if (segments[index] is RecordSegment { Text: null, Url: { Length: > 0 } url } record)
            {
                segments[index] = await TranscribeOneAsync(speech, record, url, ct).ConfigureAwait(false);
            }
        }

        return message with { Segments = segments };
    }

    /// <summary>
    /// 转写一段语音；**任何失败都只标注、不抛**（取消由上层 ct 触发的除外）。
    /// </summary>
    private async Task<MessageSegment> TranscribeOneAsync(
        ISpeechTranscriber speech,
        RecordSegment record,
        string url,
        CancellationToken ct)
    {
        // 只给 URL：MessageId / FilePath 是 NapCat 那套取音频的抓手
        // （fetch_ptt_text 要 message_id、record.data.path 要本地文件），
        // 抖音这条链路上两者都不存在 —— 传一个假值会让转写器去查一个不存在的东西。
        var clip = new AudioClip(FileId: null, Url: url);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SpeechTimeoutMs);

        try
        {
            var text = await speech.TranscribeAsync(clip, deadline.Token).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(text))
            {
                return record with { Text = text.Trim(), Transcriber = SpeechTranscriberLabel };
            }

            if (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                _logger.Warning("抖音语音转写超时（{Ms}ms），已按失败标注", SpeechTimeoutMs);
            }
            else
            {
                // 转写器自己已经把原因写进日志（取音频失败 / 接口失败 / 空文本），这里不重复刷屏
                _logger.Debug("抖音语音转写没拿到文本，已按失败标注");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 停服 / 换连接：不是转写的错，交给上层收尾
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.Warning("抖音语音转写被取消（超时 {Ms}ms），已按失败标注", SpeechTimeoutMs);
        }
        catch (Exception ex)
        {
            // 转写器按契约应该自己吞异常；这里兜一层是为了"一个坏的实现不许拖垮接收循环"
            _logger.Warning(ex, "抖音语音转写异常，已按失败标注（消息照旧投递）");
        }

        // 如实标注：试过了，但没拿到（区别于"没试"）
        return record with { TranscriptionFailed = true };
    }

    /// <summary>hello 驱动 SelfId：值变了才触发事件（避免每次重连都刷一遍持久化）。</summary>
    private void UpdateSelfId(string? selfId)
    {
        if (string.IsNullOrWhiteSpace(selfId)
            || string.Equals(_selfId, selfId, StringComparison.Ordinal))
        {
            return;
        }

        _selfId = selfId;
        _logger.Information("抖音自身账号已确认：{SelfId}", selfId);
        SelfIdChanged?.Invoke(selfId);
    }

    /// <summary>
    /// 清掉 selfId（退出登录时用）。
    /// </summary>
    /// <remarks>
    /// 不能复用 <see cref="UpdateSelfId"/>：它对 <c>null</c> 是"忽略"（防止被空帧冲掉），
    /// 结果退出登录后 selfId 一直留着，界面看起来像"还登录着"（2026-10-28 实测）。
    /// </remarks>
    private void ClearSelfId()
    {
        if (string.IsNullOrEmpty(_selfId))
        {
            return;
        }

        _selfId = null;
        _logger.Information("抖音 selfId 已清空（退出登录）");
    }
}
