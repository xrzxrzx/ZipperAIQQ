using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;
using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Agent.Events;
using ZipperAIQQ.Agent.Express;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Agent.Llm;
using ZipperAIQQ.Agent.Reply;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Steering;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Storage.Metrics;

namespace ZipperAIQQ.Agent;

public sealed partial class ChatAgent
{
    private async Task<AgentRunResult> RunCoreAsync(
        AgentRunRequest request, SteerQueue? steerQueue, CancellationToken ct)
    {
        // K-3：本轮从引导队列取「运行中插进来的消息」
        using var steerScope = SteerContext.Bind(steerQueue);

        using var activity = AgentTelemetry.Source.StartActivity("agent.run");
        activity?.SetTag("session.id", SessionId);
        activity?.SetTag("chat.type", request.Chat.Type.ToString());

        // 通道熔断 + 非关键轮次：别再叫模型（发了也发不出去）
        if (TurnShortCircuit.ShouldSkip(
                _channelHealth?.IsChannelDown(request.Chat.Platform) == true,
                CallPurposeScope.Current))
        {
            activity?.SetTag("agent.shortcircuit", CallPurposeScope.Current.ToString());
            _logger.Warning(
                "通道 {Platform} 熔断中，跳过本轮（用途 {Purpose}，会话 {SessionId}）",
                request.Chat.Platform, CallPurposeScope.Current, SessionId);

            try
            {
                await _metrics
                    .RecordAsync(new MetricEntry(SessionId, "agent.shortcircuit", 0), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "记录短路指标失败");
            }

            return new AgentRunResult(null, 0);
        }

        // 会话从库恢复（M1-C 遗留的补做）：实例存活期内只做一次。
        // 放在打 hot.window 标签之前，否则标签永远显示 0。
        await EnsureHistoryLoadedAsync(request, ct).ConfigureAwait(false);

        activity?.SetTag("hot.window", _history.Count);

        // 长期记忆检索：热窗只覆盖最近几条，很久前提过的事要靠这个找回来。
        // 检索失败不影响本轮回复 —— 少点记忆总比不回复强。
        IReadOnlyList<Storage.Messages.StoredMessage> related = [];
        try
        {
            related = await _retriever
                .RetrieveAsync(SessionId, request.UserText, topK: 5, excludeRecentCount: _options.HotWindowMessages, ct: ct)
                .ConfigureAwait(false);
            activity?.SetTag("memory.retrieved", related.Count);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "检索失败（会话 {SessionId}），本轮不带长期记忆", SessionId);
        }
        // ── 人设（D4/D12）：会话级覆盖全局，完全替换而非叠加 ──
        var persona = await _personas
            .GetAsync(request.Chat.Platform, request.Chat.Type.ToString(), request.Chat.Id, ct)
            .ConfigureAwait(false);

        // 人设正文 + 名字前缀：只给【形象】/【性格】时模型不知道自己叫什么，
        // 会影响「我是谁」的回答（实测它自己编了个名字）。
        var personaText = BuildPersonaText(persona);

        // 锚点：首次锁定后**永不改动**，保证「最初设定」一直在最前方。
        // 但人设**被改过**时必须跟着更新 —— 否则锚点还是旧的，重注入里是新的人设，
        // 两条 system 互相打架，模型通常听第一条（实测：改了人设像没生效）。
        if (!string.Equals(_anchorPersona, personaText, StringComparison.Ordinal))
        {
            _anchorPersona = personaText;
            _logger.Information("人设已刷新（会话 {SessionId}）：{Name}", SessionId, persona.Name);
        }

        // 重注入内容 = 人设 + 摘要。
        // 摘要并进这里而不是单独占一条 system —— D4 要求人设 system 恰好两条，
        // 多一条会让人分不清哪个才是"角色设定"。
        var summary = await _summaryStore.GetAsync(SessionId, ct).ConfigureAwait(false);

        // 系统提示词（与人设分开）：客户端可改；没配就用内置默认
        var configuredPrompt = await _settings.GetAsync(SystemPrompts.StorageKey, ct).ConfigureAwait(false);
        var systemPrompt = string.IsNullOrWhiteSpace(configuredPrompt)
            ? SystemPrompts.Default
            : configuredPrompt.Trim();

        var reinject = new StringBuilder(personaText);
        if (summary is not null && !string.IsNullOrWhiteSpace(summary.Summary))
        {
            reinject.AppendLine().AppendLine()
                    .AppendLine("【之前对话的摘要（供理解上下文，不必逐条回应）】")
                    .Append(summary.Summary);
            activity?.SetTag("memory.summary", "yes");
        }

        // 能力声明：工具按角色隐藏时，模型会**幻觉**「我做了」——
        // 实测：普通成员被要求写文件，它回了「test2.txt 建好了」，实际什么都没建。
        // 所以必须**告诉它没有这个能力**，而不是让它自己猜（FR-6.4 的另一半）。
        var capabilityNote = BuildCapabilityNote(
            _roles.Resolve(request.Sender.UserId, request.Chat.Platform));
        if (capabilityNote.Length > 0)
        {
            reinject.AppendLine().AppendLine(capabilityNote);
        }

        // 基础行为规则（发消息 / 表情 / 记忆 / 工具 / 主动行为 / 语气）：
        // 统一由「系统提示词」提供，客户端可改写，默认值见 SystemPrompts.Default
        reinject.AppendLine().AppendLine(systemPrompt);

        // 关系段：光有"主人是 10001"这个号码，模型认不出这个人是谁
        // （实测它只会照着念号码，不会联想到"这是拉链"）—— 所以把**昵称 + 当前身份**都给出来
        reinject.AppendLine();
        reinject.Append(await BuildRelationshipNoteAsync(request.Sender.UserId, request.Chat.Platform, ct).ConfigureAwait(false));

        // 自我身份（问题记录 02 #3/#4）：模型不知道自己的账号，
        // 就会把「A 戳了 B」当成「有人在戳我」。
        // ⚠️ 按会话所在平台取（S3-A）：多平台下 QQ 号不能当成抖音的"我自己"。
        var selfId = _channel.SelfIdFor(request.Chat.Platform) ?? _options.SelfId;
        if (!string.IsNullOrWhiteSpace(selfId))
        {
            reinject.AppendLine().AppendLine()
                    .AppendLine($"【你自己是谁】你在 {PlatformLabel(request.Chat.Platform)} 上的账号是 {selfId}；" +
                                "这条会话里出现这个号，指的就是你本人。");
        }

        // 当前平台（S3-G / 决策十）：多平台后模型必须知道自己"在哪边说话"，
        // 否则用户问"你在哪"它答不上来，查历史时也分不清条目属于哪个平台。
        reinject.AppendLine()
                .AppendLine($"【你现在的平台】{request.Chat.Platform}" +
                            $"（会话 {request.Chat.SessionId}）。跨平台查到别的会话时，结果前面会标 [会话] 来源。");

        // ── 表达档位（B6）：轮次开头取一次快照，整轮自洽 ──
        // 中途取三次（规则段 / 预算 / 卫生）会出现「规则段是亲近、预算按日常算」的半套口径。
        var isOwner = _roles.Resolve(request.Sender.UserId, request.Chat.Platform) == Role.Owner;
        var isGroup = request.Chat.Type == ChatType.Group;
        var expressSettings = _express?.Current;
        var expressLevel = expressSettings is null
            ? ExpressLevel.Daily
            : ExpressLevelPolicy.Resolve(expressSettings, request.Chat.SessionId, isGroup);
        LogExpressLevel(expressSettings, expressLevel, isGroup, request.Chat.SessionId);

        // R-11 / J-1：本轮长度预算（场景由 JEV 模式 + 是否私聊/被 @ 决定，不额外调模型）
        var lengthBudget = await ResolveLengthBudgetAsync(request, selfId, ct).ConfigureAwait(false);
        if (lengthBudget is not null)
        {
            // B6：档位联动（只放大不缩小）—— 不联动的话，规则段放开了也会被预算当场掐回去
            lengthBudget = ReplyLengthPolicy.ApplyExpress(lengthBudget, expressLevel);

            // A-23 硬上限（独立审查 P1-6）：**单聊 + 官方 qqbot** 夹回 4 条以内。
            // 表达档位会把条数放大到 6/10，而官方单聊的被动回复上限是 4 次 ——
            // 放大的部分在官方单聊上必须还回去，否则"话说到一半被平台拒"。
            // 判据留在策略层，这里只传平台与会话类型，免得别的调用点忘了夹。
            lengthBudget = ReplyLengthPolicy.ApplyPrivateChatCap(
                lengthBudget, request.Chat.Platform, request.Chat.Type, _replyLength?.Current);

            reinject.AppendLine().AppendLine(
                $"【本轮长度预算】约 {lengthBudget.MaxChars} 字以内、最多 {lengthBudget.MaxMessages} 条。" +
                "超出的内容会被压缩甚至裁掉，所以先想把什么说清楚，别铺陈。");
        }

        // 表达自由规则段（B6）：与角色设定同级，紧贴当前消息 ——
        // 档位是「当前状态」，放进锚点会在长对话里过期（锚点只装「最初设定」）。
        if (expressSettings is not null)
        {
            reinject.AppendLine().AppendLine(
                PromptRules.ExpressLiberty(
                    expressLevel, isOwner, isGroup, expressSettings.CustomRules));
        }

        // 人设守卫（第 20 项）：每次重注入都带，位置紧贴当前消息 ——
        // 长对话里人设会被上下文稀释，靠这一条把它拉回来。
        // 主人有例外（问题记录 02 #2）：主人要求改设定/称呼/扮演时照做。
        // ⚠️ 用**角色解析**判主人（S3-C：每平台一套主人），不再读写死的 "owner.userId" ——
        //    那个键只代表 QQ，抖音会话里会把它的人也当主人。
        reinject.AppendLine().AppendLine(PromptRules.PersonaGuard(isOwner));

        var messages = new List<ChatMessage>
        {
            // ① 锚点 system：永远第一条
            new(ChatRole.System, _anchorPersona),
        };

        messages.AddRange(_history);

        // ② 重注入 system：紧邻当前消息之前。
        //    位置很关键 —— 放在历史前面就退化成"和锚点差不多远"，
        //    起不到「最近又提醒一次」的作用。
        messages.Add(new ChatMessage(ChatRole.System, reinject.ToString()));

        // 时间注入（FR-15）：每条消息带时间，且每次都给发送者双名
        var memoryBlock = BuildMemoryBlock(related);
        var userLine = $"[{BeijingTime.Format(request.Now)}] {request.Sender.DisplayName}：{memoryBlock}{RenderContent(request)}";
        messages.Add(await BuildUserMessageAsync(request, userLine, ct).ConfigureAwait(false));

        // send_message 绑定当前会话（模型无法指定发给谁）
        var sent = 0;
        _lastSendFailure = null;

        // ── 免拒绝校准（B6）：只扫**最终要发出去的文本**，只纠一次，二次命中照发 ──
        // 放在这里而不是工具内部：降级发送（sent==0 时代发）走的是另一条路，
        // 两条路必须过同一道闸，否则「调了工具的被纠、没调工具的不纠」。
        var hygieneRegenerated = false;

        async Task<string> HygieneAsync(string text, CancellationToken token)
        {
            if (expressSettings is null || string.IsNullOrWhiteSpace(text))
            {
                return text;
            }

            var scan = ExpressHygiene.Scan(text);
            if (!scan.Hit)
            {
                return text;
            }

            _express?.RecordHygieneHit(scan.Category!.Value);

            if (!ExpressHygiene.ShouldRegenerate(scan, expressLevel, expressSettings, hygieneRegenerated))
            {
                // 日常档 / 开关关 / 本轮已纠过：不再动它，但要留痕（A-23：校不准不空转）。
                // 日常档是默认值，命中又不会重生成 —— 打 Warning 等于让一个常用默认档每轮刷一条日志。
                if (expressLevel == ExpressLevel.Daily)
                {
                    _logger.Debug(
                        "免拒绝校准未纠正（日常档）：{Category}｜{Preview}", scan.Category, scan.Preview);
                }
                else
                {
                    _logger.Warning(
                        "免拒绝校准未纠正（档位 {Level}，已纠过 {Regenerated}）：{Category}｜{Preview}",
                        ExpressLevelText.ToLabel(expressLevel), hygieneRegenerated, scan.Category, scan.Preview);
                }

                return text;
            }

            hygieneRegenerated = true;
            _express?.RecordHygieneRegeneration();

            var regenerated = await RegenerateForExpressAsync(
                    text, expressSettings, expressLevel, isOwner, isGroup, token)
                .ConfigureAwait(false);
            if (regenerated is null)
            {
                // 重生成失败 → 照发原文：校准是锦上添花，丢了回合成事故
                return text;
            }

            var second = ExpressHygiene.Scan(regenerated);
            if (second.Hit)
            {
                _express?.RecordHygieneHit(second.Category!.Value);
                _logger.Warning(
                    "重生成后仍命中 {Category}，照发原文（会话 {SessionId}）：{Preview}",
                    second.Category, SessionId, second.Preview);
                return text;
            }

            return regenerated;
        }

        var tool = SendMessageTool.Create(
            _channel,
            _store,
            selfId ?? BotUserId,
            request.Chat,
            _options.MaxMessagesPerCall,
            ct => _sendThrottle.WaitAsync(_options.MinSendIntervalMs, ct),
            _gallery.Resolve,
            _metrics,
            n =>
            {
                sent += n;

                // BUG-06：工具路径的生效判据 —— 注入发生在模型调用**开头**，
                // 之后任何一次成功发送都说明模型看见并回应了那条插话。
                if (n > 0)
                {
                    steerQueue?.Commit();
                }
            },
            kind => _lastSendFailure = kind,
            lengthBudget,
            lengthBudget is null
                ? null
                : (text, maxChars, token) => CondenseAsync(text, maxChars, token),
            expressSettings is { HygieneEnabled: true } ? HygieneAsync : null);

        var chatOptions = new ChatOptions
        {
            Tools = BuildTools(request, tool),
            // 温度之类先不调，保持端点默认
        };

        ChatResponse response;
        try
        {
            using var purposeScope = CallPurposeScope.Begin(CallPurpose.UserReply);
            response = await CallLlmAsync(messages, chatOptions, "llm.call", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 取消是调用方的决定，不算失败 —— 否则会污染失败计数
            throw;
        }
        catch (LlmTimeoutException ex)
        {
            _logger.Warning(
                "模型调用超时（{Seconds}s，会话 {SessionId}），已中止本轮",
                ex.TimeoutSeconds, SessionId);
            await RecordLlmFailureAsync(ex).ConfigureAwait(false);
            await RecordMetricAsync("llm.timeout", ex.TimeoutSeconds * 1000.0).ConfigureAwait(false);
            return new AgentRunResult(null, 0);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "调用模型失败（会话 {SessionId}）", SessionId);
            await RecordLlmFailureAsync(ex).ConfigureAwait(false);
            return new AgentRunResult(null, 0);
        }

        var finalText = response.Text;

        // 空输出要有据可查：开了对话增强的 safety_check 时，命中风控的响应就是「output 为空」。
        // 本轮不会发任何消息（下面的 sent==0 分支不会触发），但日志里必须能看出是"拒答"而不是"卡死"。
        if (string.IsNullOrWhiteSpace(finalText))
        {
            _logger.Warning(
                "模型返回空输出（若开启对话增强 safety_check，通常是命中风控的拒答）—— 本轮不发消息（会话 {SessionId}）",
                SessionId);
        }

        // ══════ §8.3 指令遵循漂移：该调工具却没调 ══════
        // 检测信号是"可判定的"：这一轮一条都没发出去（sent == 0），却产出了文本。
        //
        // 硬规矩：**只在没有副作用时才重试**。sent == 0 说明本轮什么都没发出去，
        // 重跑整条链是安全的；一旦本轮已经发过消息，重跑就可能把同样的话再发一遍 ——
        // 宁可这一轮答得不好，也不能让消息重复。
        // 通道坏了：不再重试（模型说什么都发不出去），也别浪费一次调用
        var channelDown = _lastSendFailure is { } lastKind && SendFailureClassifier.IsChannelDown(lastKind);

        // 定时任务的沉默哨兵（BUG-10）：SKIP 是给程序的信号，不是要发的话。
        // 这里必须先拦：漂移重试会追加那句「请调用 send_message 把你要说的话真正发出去」，
        // 模型收到就顺手把 SKIP 当内容发了出去（生产实测）——不重试既省一次调用，也不会把哨兵逼成消息。
        // 只在定时任务作用域内生效：普通聊天里主人真的只回一句 SKIP，不该被吞。
        var silentInSchedule = IsScheduleSilence(finalText);

        if (!silentInSchedule && DriftRetryPolicy.ShouldRetry(sent, finalText, _lastSendFailure))
        {
            activity?.SetTag("drift.detected", "no_tool_call");
            PublishEvent(new DriftDetectedEvent(SessionId, BeijingTime.Now, "instruction", "no_tool_call"));

            messages.Add(new ChatMessage(ChatRole.User, DriftCorrectionPrompt));
            try
            {
                using var retryScope = CallPurposeScope.Begin(CallPurpose.DriftRetry);
                var retry = await CallLlmAsync(messages, chatOptions, "llm.retry", ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(retry.Text))
                {
                    finalText = retry.Text;
                }

                activity?.SetTag("drift.retry.sent", sent);
                _logger.Information(
                    "指令遵循漂移：已回填具体原因并重试 1 次（会话 {SessionId}），重试后发出 {Sent} 条",
                    SessionId, sent);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "漂移纠正重试失败（会话 {SessionId}），转入降级发送", SessionId);
            }
        }

        else if (channelDown)
        {
            // 通道坏了：这次不重试。日志留痕，便于对照「少烧了多少次调用」。
            activity?.SetTag("drift.skipped", "channel_down");
            _logger.Warning(
                "通道不可用（{Kind}），跳过漂移重试（会话 {SessionId}）",
                _lastSendFailure, SessionId);
        }

        // ══════ §8.3 降级：连续 2 次都没调工具 → 由我们代发 ══════
        // 兜底不是"随便发发"：表情照样解析、按空行分条，与 send_message 工具**同一套解析**。
        // （上一版这里直接拼 TextSegment，结果表情变字面量、几句话挤成一条 —— 实测抓到的 bug。）
        // 定时任务的沉默哨兵：SKIP 是给程序的信号，不是要发的话 —— 代发路径同样不能把它当正文发出去。
        if (!IsScheduleSilence(finalText) && sent == 0 && !string.IsNullOrWhiteSpace(finalText) && !channelDown)
        {
            var parts = MessageContentParser.SplitByBlankLine(finalText, _options.MaxMessagesPerCall);

            // A-23 硬上限（复检 P2）：代发路径此前只看 MaxMessagesPerCall(5)，不看本轮预算 ——
            // 官方单聊在"模型两次都没调工具、由我们代发"时仍可能发 5 条，越过 4 次被动回复上限。
            // 这里按同一套策略夹一次（判据留在 ReplyLengthPolicy，调用点只传值）。
            var envelope = new ReplyLengthBudget(
                MaxChars: int.MaxValue,
                MaxMessages: _options.MaxMessagesPerCall);
            var capped = ReplyLengthPolicy.ApplyPrivateChatCap(
                envelope, request.Chat.Platform, request.Chat.Type, _replyLength?.Current);
            if (capped.MaxMessages < parts.Count)
            {
                parts = parts.Take(capped.MaxMessages).ToList();
            }

            foreach (var part in parts)
            {
                // 降级路径同样要过免拒绝校准：它与工具路径是同一个用户可见结果
                var partText = await HygieneAsync(part, ct).ConfigureAwait(false);

                var segments = MessageContentParser.Parse(partText, _gallery.Resolve, out var skipReason);

                // 这一条只含图库里查不到的图名：解析后一个段都不剩。
                // 绝不能把标记原文当话发出去（BUG-9），也不能因此影响别的分条 —— 跳过这一条就好。
                if (segments.Count == 0)
                {
                    _logger.Debug(
                        "降级代发跳过一条空解析（会话 {SessionId}）：{Reason}", SessionId, skipReason);
                    continue;
                }

                // 会话级最小发送间隔（防风控）：不是"第几条之后才等"，而是每次真正发送前都排一次队
                await _sendThrottle.WaitAsync(_options.MinSendIntervalMs, ct).ConfigureAwait(false);

                if (await TrySendAsync(request.Chat, segments, ct).ConfigureAwait(false))
                {
                    sent++;

                    // BUG-06：代发路径同样算落地 —— 这条代发文本是在注入之后生成的
                    steerQueue?.Commit();
                }
            }

            activity?.SetTag("drift.degraded", "yes");
            PublishEvent(new SendDegradedEvent(SessionId, BeijingTime.Now, sent));
            _logger.Warning(
                "降级发送（会话 {SessionId}）：连续 2 次未调用工具，已代发 {Sent} 条",
                SessionId, sent);
        }

        // 更新历史
        _history.Add(new ChatMessage(ChatRole.User, userLine));
        // 定时任务的沉默哨兵不进历史：SKIP 不是"我说过的话"，
        // 留在历史里会让下一轮继续模仿它（生产上就是这么一轮轮传下去的）。
        if (!string.IsNullOrWhiteSpace(finalText) && !IsScheduleSilence(finalText))
        {
            _history.Add(new ChatMessage(ChatRole.Assistant, finalText));
        }

        TrimHistory();

        activity?.SetTag("messages.sent", sent);
        activity?.SetStatus(ActivityStatusCode.Ok);

        return new AgentRunResult(finalText, sent);
    }

    /// <summary>
    /// 本轮文本是不是定时任务的沉默哨兵（<c>SKIP</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// SKIP 是**给程序的信号**，不是要发的话（BUG-10）：定时任务到点时模型用「只输出 SKIP」
    /// 表达"这没必要提醒"。没有这道闸，它会顺着漂移重试 / 降级代发 / 工具调用被真发出去。
    /// </para>
    /// <para>
    /// **只在定时任务作用域内**判：普通聊天里主人真的只回一句 SKIP，那是他的原话，不该被吞。
    /// </para>
    /// </remarks>
    private static bool IsScheduleSilence(string? text) =>
        ScheduleExecutionScope.IsActive && ReplySilence.IsSilence(text);
}
