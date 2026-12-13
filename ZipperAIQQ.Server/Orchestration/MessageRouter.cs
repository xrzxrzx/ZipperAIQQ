using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Events;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Memory;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Storage.Messages;

namespace ZipperAIQQ.Server.Orchestration;

/// <summary>
/// 消息路由：收事件 → 落库 → 判断是否该回 → 交给对应的 agent。
/// </summary>
/// <remarks>
/// <para>M1-B 只处理**私聊**：群聊消息仍会落库，但不触发回复。</para>
/// <para>回复模式（mention / every）在 M1-C 补；群聊要判断是否 @ 到机器人，需要 self_id。</para>
/// </remarks>
public sealed class MessageRouter : BackgroundService
{
    private readonly IMessageChannel _channel;
    private readonly IMessageStore _store;
    private readonly IChatAgentPool _agents;
    private readonly MemoryRetriever _retriever;
    private readonly Commands.CommandRouter _commands;
    private readonly Agent.Security.IRoleResolver _roles;
    private readonly Agent.IReplyModeDecider _replyModes;
    private readonly Notices.NoticeResponder _noticeResponder;
    private readonly External.ExternalWsHub _external;
    private readonly Configuration.ServerOptions _options;
    private readonly Identity.ISelfIdRegistry _selfIds;
    private readonly Identity.QqBotOwnerBinding _qqBotClaims;
    private readonly IChatFilter _filter;
    private readonly TurnCoordinator _turns;
    private readonly ILogger _logger;

    public MessageRouter(
        IMessageChannel channel,
        IMessageStore store,
        IChatAgentPool agents,
        MemoryRetriever retriever,
        Commands.CommandRouter commands,
        Agent.Security.IRoleResolver roles,
        Agent.IReplyModeDecider replyModes,
        Notices.NoticeResponder noticeResponder,
        External.ExternalWsHub external,
        Configuration.ServerOptions options,
        Identity.ISelfIdRegistry selfIds,
        Identity.QqBotOwnerBinding qqBotClaims,
        IChatFilter filter,
        TurnCoordinator turns,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(retriever);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(replyModes);
        ArgumentNullException.ThrowIfNull(noticeResponder);
        ArgumentNullException.ThrowIfNull(external);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(selfIds);
        ArgumentNullException.ThrowIfNull(qqBotClaims);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(logger);

        _channel = channel;
        _store = store;
        _agents = agents;
        _retriever = retriever;
        _commands = commands;
        _roles = roles;
        _replyModes = replyModes;
        _noticeResponder = noticeResponder;
        _external = external;
        _options = options;
        _selfIds = selfIds;
        _qqBotClaims = qqBotClaims;
        _filter = filter;
        _turns = turns;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _channel.StartAsync(stoppingToken).ConfigureAwait(false);
        _logger.Information("消息路由已启动，等待事件…");

        await foreach (var evt in _channel.ReceiveAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                switch (evt)
                {
                    case IncomingMessage msg:
                        _external.PublishMessage(msg);
                        await HandleMessageAsync(msg, stoppingToken).ConfigureAwait(false);
                        break;

                    case IncomingNotice notice:
                        // M2-E：落库 + 按配置决定是否响应（默认只记录，FR-18.3）
                        // 自激兜底：通道层已按动态 SelfId 过滤过；这里再用配置里的自 ID 拦一次，
                        // 以防换成别的通道实现时漏判（问题记录 #39）
                        //
                        // ⚠️ selfId 必须**按平台**取（S3-A）：QQ 号 ≠ 抖音 uid，
                        // 拿 QQ 的 id 去判抖音通知，"是不是自己"必然判错。
                        var noticeSelfId = ResolveSelfId(notice.Chat.Platform);
                        if (NoticeSelfPolicy.ShouldDrop(notice, noticeSelfId))
                        {
                            _logger.Information(
                                "丢弃自身相关通知（路由层兜底）：{Type}（Actor={Actor}, Target={Target}, Self={Self}）",
                                notice.Type,
                                notice.Actor?.UserId,
                                notice.Target?.UserId,
                                noticeSelfId);
                            break;
                        }

                        _external.PublishNotice(notice);
                        await _noticeResponder.HandleAsync(notice, stoppingToken).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 单条消息出错不能把整个接收循环带崩
                _logger.Error(ex, "处理事件失败");
            }
        }
    }

    /// <summary>同一会话的收集窗口（毫秒）：这段时间内到达的消息合并成一批。</summary>
    private const int CollectWindowMs = 600;

    /// <summary>
    /// 取"我在这个平台上是谁"：优先通道运行时发现的，其次配置（S3-A 平台化）。
    /// </summary>
    /// <remarks>
    /// 一定要按平台取：QQ 号与抖音 uid 完全无关，用错平台等于永远判错"有没有 @ 我"。
    /// 两者都没有时返回空串 —— 上层据此走保守分支（群聊 mention 模式不回）。
    /// </remarks>
    private string ResolveSelfId(string platform) =>
        _channel.SelfIdFor(platform)
        ?? _options.SelfIdFor(platform)
        ?? _selfIds.Get(platform)
        ?? string.Empty;

    /// <summary>同一会话的收集窗口缓冲。</summary>
    private sealed class SessionBuffer
    {
        public readonly List<IncomingMessage> Messages = [];

        /// <summary>判定为「应引导当前轮」的消息 id（K-3）。</summary>
        public readonly HashSet<string> SteerIds = new(StringComparer.Ordinal);
        public bool Processing;

        /// <summary>已从字典摘除：拿到它的处理循环要让调用方重新取新缓冲。</summary>
        public bool Retired;
    }

    private readonly ConcurrentDictionary<string, SessionBuffer> _buffers = new(StringComparer.Ordinal);

    private async Task HandleMessageAsync(IncomingMessage msg, CancellationToken ct)
    {
        // ① 先落库（H-5：**一律入库**，被名单拦下的也留档，只是不处理）
        var allowed = _filter.IsAllowed(msg.Chat);
        if (!allowed)
        {
            msg = msg with { Blocked = true };
        }

        var id = await _store.AppendAsync(msg, ct).ConfigureAwait(false);

        if (!allowed)
        {
            _logger.Debug(
                "会话 {Session} 未通过名单：消息 #{Id} 已留档，不处理（不回复 / 不执行命令）",
                msg.Chat.SessionId, id);
            return;
        }

        // B3：记录 qqbot 的第一个私聊发送者（待认领主人；已有主人 / 非 qqbot 时是空操作，内部自己吞异常）
        await _qqBotClaims.RecordFirstSenderAsync(msg.Sender, msg.Chat, ct).ConfigureAwait(false);

        // ② 命令优先（FR-9.1）：命中就执行并回复，**不进 agent**
        //    没命中（比如 "/foo" 这种普通文本）继续走原流程，用户无感知（9.2）
        //
        //    ⚠️ 群聊里必须 **@ 机器人** 才执行命令：
        //    否则群里任何人随手打一句 /help 都会触发，等于把机器人变成群里的公共命令台。
        var role = _roles.Resolve(msg.Sender.UserId, msg.Chat.Platform);
        var selfId = ResolveSelfId(msg.Chat.Platform);
        var commandAllowed = msg.Chat.Type == ChatType.Private || _replyModes.IsMentioned(msg, selfId);

        if (!commandAllowed)
        {
            _logger.Debug("群聊未 @ 机器人，命令不触发（会话 {Session}）", msg.Chat.SessionId);
        }
        else if (await _commands.TryExecuteAsync(msg, role, ct).ConfigureAwait(false))
        {
            return;
        }

        // ② 补算向量（M1-C 检索的前提）。
        //    失败不影响本轮回复 —— 顶多是这条以后检索不到，不能因为向量化失败就不回话。
        try
        {
            await _retriever.BackfillAsync(msg.Chat.SessionId, maxBatch: 10, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "向量补算失败（会话 {Session}）", msg.Chat.SessionId);
        }

        if (msg.Sender.UserId == "unknown")
        {
            _logger.Warning("消息 #{Id} 缺少发送者信息，跳过", id);
            return;
        }

        // ③ 回复触发模式（FR-11）：every / mention / jev
        //    ⚠️ 群聊不再硬性跳过 —— 由模式决定（mention 只在被 @ 时回）。
        //    jev 判断失败会**降级为 mention**，不会阻塞、不会丢消息。
        var mode = await _replyModes
            .GetModeAsync(msg.Chat.SessionId, ct)
            .ConfigureAwait(false);

        var verdict = await _replyModes.DecideAsync(msg, selfId, ct).ConfigureAwait(false);
        if (!verdict.ShouldReply)
        {
            _logger.Debug("会话 {Session} 按回复模式不需要响应（{Mode}）", msg.Chat.SessionId, mode);
            return;
        }

        // ③ 放进该会话的缓冲区；若已有处理循环，它会在下一轮把它一起取走
        SessionBuffer buffer;
        while (true)
        {
            buffer = _buffers.GetOrAdd(msg.Chat.SessionId, _ => new SessionBuffer());
            lock (buffer)
            {
                // 缓冲已在本批结束时从字典摘除：重新 GetOrAdd，避免两条处理循环并发
                if (buffer.Retired)
                {
                    continue;
                }

                buffer.Messages.Add(msg);

                if (verdict.PreferSteer && !string.IsNullOrWhiteSpace(msg.EventId))
                {
                    buffer.SteerIds.Add(msg.EventId);
                }
                if (buffer.Processing)
                {
                    return;
                }

                buffer.Processing = true;
            }

            break;
        }

        _ = ProcessBatchAsync(msg.Chat, buffer, ct);
    }

    /// <summary>一轮里处理一批消息（由 <see cref="TurnCoordinator"/> 串行调度）。</summary>
    private async Task RunTurnAsync(ChatRef chat, IReadOnlyList<IncomingMessage> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }

        var last = batch[^1];
        var agent = _agents.GetOrCreate(chat);

        var result = await agent.RunAsync(new AgentRunRequest
        {
            Chat = chat,
            Sender = last.Sender,
            Now = last.OccurredAt,
            UserText = last.PlainText,
            // 段必须**合并整批**（BUG-02）：图片 / 语音只在各自那条消息里，
            // 只取最后一条的段会把先前那条的图彻底丢掉 —— ChatAgent 的 hasImage
            // 与视觉投喂都看这一份，丢了就等于「读不到图片」。见 BatchSegments。
            Segments = BatchSegments.Merge(batch),
            Batch = batch,
        }, ct).ConfigureAwait(false);

        _logger.Information("会话 {Session} 合并 {Count} 条 → 发出 {Sent} 条",
            chat.SessionId, batch.Count, result.MessagesSent);
    }

    /// <summary>
    /// 处理同一会话的一批消息。
    /// </summary>
    /// <remarks>
    /// **为什么要合并而不是逐条**：连发 5 条会变成 5 次模型调用（每次 1~2 秒），
    /// 而且 AI 会把同一件事分别回 5 遍。合并成一批只调一次，也更像真人的反应。
    /// </remarks>
    private async Task ProcessBatchAsync(ChatRef chat, SessionBuffer buffer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // 收集窗口：给后到的消息一点时间并入同一批
                await Task.Delay(CollectWindowMs, ct).ConfigureAwait(false);

                List<IncomingMessage> batch;
                lock (buffer)
                {
                    batch = [.. buffer.Messages];
                    buffer.Messages.Clear();
                }

                if (batch.Count == 0)
                {
                    break;
                }

                // K-2：交给轮次协调器 —— 同一会话串行；跑/挂起中到达的批次并入当前轮
                var preferSteer = chat.Type == ChatType.Private ||
                                  batch.Any(m => m.EventId is { } id && buffer.SteerIds.Remove(id));

                // E（BUG-06）：群聊默认**永不** steer —— 用户看到的就是「插话没反应」。
                // 这里不改策略（那是产品决定），只把判定现场留下来：
                // 会话 / 通道类型 / 当前回复模式 / preferSteer 结论 / 这批为什么没 steer。
                // 只有 Debug 打开时才去读模式（多一次库读，不为关掉的日志买单）。
                if (!preferSteer && _logger.IsEnabled(LogEventLevel.Debug))
                {
                    var mode = await _replyModes
                        .GetModeAsync(chat.SessionId, ct)
                        .ConfigureAwait(false);

                    _logger.Debug(
                        "会话 {Session} 本批不引导当前轮：chat.Type={ChatType}，回复模式 {Mode}，"
                        + "preferSteer=false（群聊只有 JEV 判 steer_now 才会引导），{Count} 条按排队处理",
                        chat.SessionId, chat.Type, mode, batch.Count);
                }

                await _turns.SubmitAsync(
                    chat,
                    batch,
                    (messages, token) => RunTurnAsync(chat, messages, token),
                    ct,
                    preferSteer).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "批处理失败（会话 {Session}）", chat.SessionId);
        }
        finally
        {
            var retired = false;

            lock (buffer)
            {
                buffer.Processing = false;
                if (buffer.Messages.Count > 0)
                {
                    // 竞态兜底：置空闲的瞬间又来了消息，重新拉起循环，
                    // 否则这些消息会永远躺在缓冲区里没人处理。
                    buffer.Processing = true;
                    _ = ProcessBatchAsync(chat, buffer, ct);
                }
                else
                {
                    // 空且空闲：摘掉字典项，防止长期运行后 _buffers 只增不删。
                    // 先置 Retired（与入队路径同一把锁校验），再精确移除；竞态下入队方
                    // 会看到 Retired 并重新 GetOrAdd，不会出现两条并发循环。
                    buffer.Retired = true;
                    retired = true;
                }
            }

            if (retired)
            {
                _buffers.TryRemove(
                    new KeyValuePair<string, SessionBuffer>(chat.SessionId, buffer));
            }
        }
    }
}
