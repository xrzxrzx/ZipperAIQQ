using System.Collections.Concurrent;
using Serilog;
using ZipperAIQQ.Agent.Steering;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Storage.Metrics;
using ZipperAIQQ.Storage.Turns;

namespace ZipperAIQQ.Server.Orchestration;

/// <summary>轮次状态（R-04 / R-10，K-2）。</summary>
public enum TurnState
{
    Idle = 0,
    Running = 1,
    Suspended = 2,
}

/// <summary>收轮原因（静默审计用）。</summary>
public enum TurnEndReason
{
    /// <summary>挂起超时，正常收轮。</summary>
    Suspended = 0,

    /// <summary>没有启用挂起，处理完即收轮。</summary>
    Immediate = 1,

    /// <summary>取消（停机）。</summary>
    Cancelled = 2,

    /// <summary>处理过程抛异常。</summary>
    Failed = 3,
}

/// <summary>轮次配置（拍板：挂起 3 分钟、静默收轮）。</summary>
public sealed record TurnOptions
{
    public bool SuspendedEnabled { get; init; } = true;

    public TimeSpan SuspendTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>连续引导上限（拍板：2）；达到后强制跑完，新消息只排队。</summary>
    public int MaxSteers { get; init; } = 2;
}

/// <summary>
/// 会话轮次协调器（K-2）：同一会话**永不并行两轮**，一轮可跨空挂起等待下一条消息。
/// </summary>
/// <remarks>
/// <para>
/// 设计取舍：不做「长生命周期轮」的复杂状态机，而是把「一轮」定义为
/// 「连续处理若干批消息，直到挂起超时」。这样：
/// 没有消息就等着，等到了就继续同一轮，等超时就收轮。
/// </para>
/// <para>
/// 队列语义（K-3 起）：运行/挂起中到达的消息进 <c>_pending</c>；
/// 私聊默认 steer（本轮下一次模型调用前注入），群聊由 JEV 决定（后续接入）。
/// 本类只保证**串行与不丢**，注入策略由调用方决定。
/// </para>
/// </remarks>
public sealed class TurnCoordinator
{
    private readonly TurnOptions _options;
    private readonly IMetricsStore _metrics;
    private readonly ILogger _logger;
    private readonly ITurnLogStore? _turnLogs;
    private readonly ConcurrentDictionary<string, SessionTurn> _turns = new(StringComparer.Ordinal);

    public TurnCoordinator(
        TurnOptions options,
        IMetricsStore metrics,
        ILogger logger,
        ITurnLogStore? turnLogs = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _metrics = metrics;
        _logger = logger;
        _turnLogs = turnLogs;
    }

    private sealed class SessionTurn
    {
        public readonly object Gate = new();
        public readonly List<IncomingMessage> Pending = [];
        public TaskCompletionSource<bool>? Wakeup;
        public readonly SteerQueue Steer = new();
        public int SteerCount;
        public TurnState State = TurnState.Idle;
        public int FollowUpCount;
    }

    /// <summary>
    /// 提交一批消息。若该会话正在跑/挂起，则并入队列（followUp），由正在跑的循环接手。
    /// </summary>
    /// <summary>取某会话的引导队列（ChatAgent 每轮绑定到 <see cref="SteerContext"/>）。</summary>
    public SteerQueue SteerQueueFor(string sessionId) =>
        _turns.GetOrAdd(sessionId, _ => new SessionTurn()).Steer;

    public Task SubmitAsync(
        ChatRef chat,
        IReadOnlyList<IncomingMessage> batch,
        Func<IReadOnlyList<IncomingMessage>, CancellationToken, Task> handler,
        CancellationToken ct,
        bool preferSteer = false)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(handler);

        if (batch.Count == 0)
        {
            return Task.CompletedTask;
        }

        var turn = _turns.GetOrAdd(chat.SessionId, _ => new SessionTurn());

        // 本批真正进了引导队列的条数（0 = 走的排队分支）。
        // 用「标记」而不是就地 return：指标必须写在 lock 外（lock 里不许 await）。
        var steered = 0;

        lock (turn.Gate)
        {
            if (turn.State == TurnState.Idle)
            {
                turn.State = TurnState.Running;
                turn.Pending.AddRange(batch);
                _ = Task.Run(() => RunLoopAsync(chat, turn, handler, ct), CancellationToken.None);
                return Task.CompletedTask;
            }

            // K-3：私聊默认 steer —— 注入当前轮的下一次模型调用，不另起一批
            var queued = true;

            if (preferSteer && turn.State == TurnState.Running)
            {
                if (turn.SteerCount >= _options.MaxSteers)
                {
                    // 连续引导上限（拍板 2）：达到后不许再打断，全部排队。
                    // ⚠️ 这条分支只记账、不自己 AddRange —— 排队动作统一在下面那一处做，
                    // 否则同一批消息会被塞进 Pending 两次（= 同一句话要回两遍）。
                    _logger.Information(
                        "会话 {Session} 引导已达上限 {Max}，本轮改为排队（{Count} 条）",
                        chat.SessionId, _options.MaxSteers, batch.Count);
                }
                else
                {
                    turn.SteerCount++;
                    foreach (var message in batch)
                    {
                        turn.Steer.Enqueue(message.PlainText);
                    }

                    steered = batch.Count;
                    queued = false;

                    _logger.Debug("会话 {Session} 运行中收到 {Count} 条，已进引导队列",
                        chat.SessionId, batch.Count);
                }
            }

            if (queued)
            {
                // 其余情况（群聊 / 挂起中）：并入队列。挂起中的等待者被唤醒 → 继续同一轮
                turn.Pending.AddRange(batch);
                turn.FollowUpCount += batch.Count;
                turn.Wakeup?.TrySetResult(true);

                _logger.Debug(
                    "会话 {Session} 在 {State} 状态收到 {Count} 条，已并入当前轮（累计 {FollowUp} 条）",
                    chat.SessionId, turn.State, batch.Count, turn.FollowUpCount);
            }
        }

        // F（BUG-06 观测）：真正入队列的那一批才记 turn.steer —— 生产上终于能查到「插了几次」。
        // 名字取自 MetricKindCatalog，别在这里自造。
        return steered > 0
            ? RecordAsync(chat.SessionId, "turn.steer", steered, ct)
            : Task.CompletedTask;
    }

    private async Task RunLoopAsync(
        ChatRef chat,
        SessionTurn turn,
        Func<IReadOnlyList<IncomingMessage>, CancellationToken, Task> handler,
        CancellationToken ct)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var reason = TurnEndReason.Immediate;
        var restart = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                List<IncomingMessage> current;
                lock (turn.Gate)
                {
                    if (turn.Pending.Count == 0)
                    {
                        break;
                    }

                    current = [.. turn.Pending];
                    turn.Pending.Clear();
                    turn.State = TurnState.Running;
                }

                await handler(current, ct).ConfigureAwait(false);

                if (!_options.SuspendedEnabled)
                {
                    break;
                }

                TaskCompletionSource<bool>? wakeup = null;
                int pendingNow;
                lock (turn.Gate)
                {
                    pendingNow = turn.Pending.Count;
                    if (pendingNow == 0)
                    {
                        wakeup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        turn.Wakeup = wakeup;
                        turn.State = TurnState.Suspended;
                    }
                }

                if (wakeup is null)
                {
                    // 处理期间又来了消息（或被退回的插话）：直接续轮。
                    // F（BUG-06 观测）：这里就是「排队 / 退回的插话真正被处理」的入口，记一条 turn.followup。
                    await RecordAsync(chat.SessionId, "turn.followup", pendingNow, ct).ConfigureAwait(false);
                    continue;
                }

                await RecordAsync(chat.SessionId, "turn.suspended", 0, ct).ConfigureAwait(false);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(_options.SuspendTimeout);

                try
                {
                    await wakeup.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    reason = TurnEndReason.Suspended;
                    break;   // 挂起超时 → 收轮
                }
                finally
                {
                    lock (turn.Gate)
                    {
                        turn.Wakeup = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            reason = TurnEndReason.Cancelled;
        }
        catch (Exception ex)
        {
            reason = TurnEndReason.Failed;
            _logger.Error(ex, "会话 {Session} 的轮次处理失败", chat.SessionId);
        }
        finally
        {
            var elapsed = (DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;

            // 没来得及注入的引导消息：退回 pending，下一轮处理（不能静默丢）
            //
            // BUG-06：还要先退回**已注入但没生效**的那些 —— 「drain 即消费」会让它们彻底消失。
            // RollbackInFlight 是幂等的、且把文本放回**队头**，所以紧接着这一次 Drain 拿到的就是
            // 「已注入未生效的（更早到达）+ 还没来得及注入的」，顺序天然正确。
            // ⚠️ 不要再把 RollbackInFlight 的返回值 Concat 进来：它已经把文本放回队列了，
            //    那样同一条会被收进来两次（= 同一句话回两遍）。
            turn.Steer.RollbackInFlight();
            var pendingSteer = turn.Steer.Drain();

            // 这一批已经交给 pending 接管：清空在途记录，否则**下一轮收轮会二次退回**
            turn.Steer.Commit();

            foreach (var text in pendingSteer)
            {
                turn.Pending.Add(new IncomingMessage
                {
                    Chat = chat,
                    Sender = new SenderInfo { UserId = "steer", Nickname = "插入消息" },
                    Segments = [new TextSegment(text)],
                    OccurredAt = DateTimeOffset.UtcNow,
                });
            }

            lock (turn.Gate)
            {
                // 收轮与「新消息」之间的竞态：有积压就**保持 Running**直接续跑，
                // 不能先回 Idle —— 否则 Submit 会另起一条循环，两条循环并发处理同一会话。
                restart = turn.Pending.Count > 0;
                turn.State = restart ? TurnState.Running : TurnState.Idle;
                turn.Wakeup = null;
            }

            await RecordAsync(chat.SessionId, "turn.duration", elapsed, CancellationToken.None).ConfigureAwait(false);

            // K-5：静默收轮的唯一产物 —— 审计一行（失败不影响收轮）
            if (_turnLogs is not null)
            {
                try
                {
                    await _turnLogs.AppendAsync(new TurnLog(
                        0,
                        chat.SessionId,
                        startedAt,
                        DateTimeOffset.UtcNow,
                        reason.ToString(),
                        turn.SteerCount,
                        turn.FollowUpCount), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "轮次审计写入失败（会话 {Session}）", chat.SessionId);
                }
            }
            _logger.Information(
                "会话 {Session} 收轮：原因 {Reason}，耗时 {Elapsed:F0}ms，followUp {FollowUp} 条",
                chat.SessionId, reason, elapsed, turn.FollowUpCount);

            turn.FollowUpCount = 0;
            turn.SteerCount = 0;

            // 收轮瞬间又来了消息：保持 Running 续跑（上面已判定），不能丢
        }

        if (restart)
        {
            _ = Task.Run(() => RunLoopAsync(chat, turn, handler, CancellationToken.None), CancellationToken.None);
        }
    }

    private async Task RecordAsync(string sessionId, string kind, double value, CancellationToken ct)
    {
        try
        {
            await _metrics.RecordAsync(new MetricEntry(sessionId, kind, value), ct).ConfigureAwait(false);
        }
        catch
        {
            // 指标是观测，不是功能
        }
    }
}
