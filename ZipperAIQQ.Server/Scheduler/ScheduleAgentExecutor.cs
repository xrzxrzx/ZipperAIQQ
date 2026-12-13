using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Agent.Reply;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Storage.Schedules;

namespace ZipperAIQQ.Server.Scheduler;

/// <summary>一次定时任务的执行结论。</summary>
public enum ScheduleExecutionOutcome
{
    /// <summary>Agent 发了至少一条。</summary>
    Sent = 0,

    /// <summary>Agent 决定不发（必须留审计理由）。</summary>
    SkippedByAgent = 1,

    /// <summary>Agent 超时没决策，按兜底模板发了原内容。</summary>
    TimedOutDefaultSent = 2,

    /// <summary>执行失败（由轮询器走重试/上限）。</summary>
    Failed = 3,

    /// <summary>目标通道熔断中，本轮直接跳过（不算失败、不触发提醒）。</summary>
    ChannelDownSkipped = 4,

    /// <summary>
    /// 主动消息被平台拒（无权限 / 超配额）——**直接失败，不重试**（Q-4 已定）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="Failed"/> 的区别就是"要不要重试"：无权限重试一百次还是没权限，
    /// 超频控延后重试只会变成"过一会儿莫名冒一句"。<see cref="Detail"/> 带可读原因。
    /// </remarks>
    ProactiveBlocked = 5,
}

public sealed record ScheduleExecutionResult(ScheduleExecutionOutcome Outcome, string? Detail);

/// <summary>执行一次定时任务（G-2）。</summary>
public interface IScheduleExecutor
{
    Task<ScheduleExecutionResult> ExecuteAsync(ScheduledTask task, CancellationToken ct);
}

/// <summary>
/// 把定时任务投给**目标会话的 Agent**，由它决定发什么 / 要不要发（D-08）。
/// </summary>
/// <remarks>
/// <para>
/// 旧实现到点直接 <c>channel.SendAsync</c>：没有上下文、不会改写、失败也没人管。
/// 现在交给人格 agent；代价是**每个任务一次模型调用**（用户已拍板接受）。
/// </para>
/// <para>
/// 两道保险：① <see cref="ScheduleExecutionScope"/> 期间禁止再建定时任务（防套娃）；
/// ② 超时（默认 60s）没决策就按原内容兜底发一条 —— 定了时却完全没动静比发得笨更糟。
/// </para>
/// </remarks>
public sealed class ScheduleAgentExecutor : IScheduleExecutor
{
    private readonly IChatAgentPool _agents;
    private readonly IMessageChannel _channel;
    private readonly IScheduleExecutionStore _executions;
    private readonly ILogger _logger;
    private readonly ZipperAIQQ.Server.Channels.ChannelHealthRegistry? _health;
    private readonly ZipperAIQQ.Server.Channels.IProactiveSendGuard? _proactive;

    public ScheduleAgentExecutor(
        IChatAgentPool agents,
        IMessageChannel channel,
        IScheduleExecutionStore executions,
        ILogger logger,
        ZipperAIQQ.Server.Channels.ChannelHealthRegistry? health = null,
        ZipperAIQQ.Server.Channels.IProactiveSendGuard? proactive = null)
    {
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(executions);
        ArgumentNullException.ThrowIfNull(logger);

        _agents = agents;
        _channel = channel;
        _executions = executions;
        _logger = logger;
        _health = health;
        _proactive = proactive;
    }

    /// <summary>等 Agent 决策的上限。</summary>
    public TimeSpan DecisionTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public async Task<ScheduleExecutionResult> ExecuteAsync(ScheduledTask task, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);

        // 通道熔断时**别再撞墙**：定时任务每分钟一次地失败，既没有意义又会拖慢服务
        if (_health is not null && _health.Get(task.Chat.Platform).IsChannelDown)
        {
            _logger.Warning(
                "定时任务 #{Id} 跳过：通道 {Platform} 熔断中（会话 {SessionId}）",
                task.Id, task.Chat.Platform, task.Chat.SessionId);

            return await RecordAsync(
                task,
                ScheduleExecutionOutcome.ChannelDownSkipped,
                $"通道 {task.Chat.Platform} 熔断中，本轮跳过",
                ct).ConfigureAwait(false);
        }

        // B4：定时任务到点发的是**主动消息**（没有 msg_id），官方平台要先查开关。
        // 放在投 Agent **之前**：开关关着时白叫一次模型，钱和时间都白花。
        var gate = await CheckProactiveAsync(task, ct).ConfigureAwait(false);
        if (!gate.Allowed)
        {
            _logger.Warning(
                "定时任务 #{Id} 的主动消息被拦下（不重试）：{Reason}",
                task.Id, gate.Reason);

            return await RecordAsync(
                task,
                ScheduleExecutionOutcome.ProactiveBlocked,
                gate.Reason,
                ct).ConfigureAwait(false);
        }

        using var scheduleScope = ScheduleExecutionScope.Begin();
        using var purposeScope = CallPurposeScope.Begin(CallPurpose.SchedulePolish);

        var instruction =
            $"【定时任务 #{task.Id} 到点】这是你之前给自己/主人的提醒，原内容如下：\n" +
            $"「{task.Content}」\n" +
            "请结合当前对话与人设，决定要不要发、发什么、分几条发（用 send_message）。" +
            "如果确实已经没有提醒的必要（例如对方刚刚已经做过），就只输出 SKIP，不要发消息。" +
            "注意：SKIP 是**给程序的沉默信号**，不是一句要给对方看的话 —— " +
            "不要用 send_message 把它发出去，也不要把它写进任何消息正文。";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DecisionTimeout);

        try
        {
            var result = await _agents
                .GetOrCreate(task.Chat)
                .RunAsync(
                    new AgentRunRequest
                    {
                        Chat = task.Chat,
                        Sender = new SenderInfo { UserId = ChatAgent.BotUserId },
                        UserText = instruction,
                        Segments = [new TextSegment(instruction)],
                        Now = BeijingTime.Now,
                    },
                    timeoutCts.Token)
                .ConfigureAwait(false);

            // BUG-10：SKIP 是给程序的沉默信号。模型偶尔会先调 send_message("SKIP") 再输出 SKIP，
            // 那种"发出去的只有哨兵"的轮次不能记成 Sent（否则主人收到一条 SKIP，执行记录还写着已发送）。
            if (ReplySilence.IsSilence(result.FinalText))
            {
                var silentDetail = result.MessagesSent > 0
                    ? $"Agent 判定无需提醒（沉默信号 SKIP：本轮发出的 {result.MessagesSent} 条只含哨兵，按未发送处理）"
                    : "Agent 判定无需提醒（沉默信号 SKIP）";

                return await RecordAsync(task, ScheduleExecutionOutcome.SkippedByAgent, silentDetail, ct)
                    .ConfigureAwait(false);
            }

            if (result.MessagesSent > 0)
            {
                return await RecordAsync(task, ScheduleExecutionOutcome.Sent, null, ct).ConfigureAwait(false);
            }

            // 没发：可能是模型输出 SKIP，也可能是漂移兜底也失败。都按「决定不发」记，理由留正文。
            var reason = string.IsNullOrWhiteSpace(result.FinalText) ? "Agent 未发送（无正文）" : Truncate(result.FinalText, 200);
            return await RecordAsync(task, ScheduleExecutionOutcome.SkippedByAgent, reason, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _logger.Warning("定时任务 #{Id} 的 Agent 决策超时（{Timeout}s），按原内容兜底发送",
                task.Id, DecisionTimeout.TotalSeconds);

            await _channel.SendAsync(
                new OutgoingMessage
                {
                    Chat = task.Chat,
                    Segments = BuildSegments(task),
                },
                ct).ConfigureAwait(false);

            return await RecordAsync(task, ScheduleExecutionOutcome.TimedOutDefaultSent,
                $"超时 {DecisionTimeout.TotalSeconds:F0}s，已按原内容发送", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RecordAsync(task, ScheduleExecutionOutcome.Failed, ex.Message, CancellationToken.None)
                .ConfigureAwait(false);
            throw;   // 交给轮询器的重试/上限逻辑
        }
    }

    private async Task<ScheduleExecutionResult> RecordAsync(
        ScheduledTask task,
        ScheduleExecutionOutcome outcome,
        string? detail,
        CancellationToken ct)
    {
        await _executions.AppendAsync(
            new ScheduleExecution(0, task.Id, outcome.ToString(), detail, BeijingTime.Now), ct)
            .ConfigureAwait(false);

        return new ScheduleExecutionResult(outcome, detail);
    }

    /// <summary>
    /// 主动消息预检（B4 / Q-4）。
    /// </summary>
    /// <remarks>
    /// 没有守卫就放行：<c>qq</c> / <c>douyin</c> 与不走容器的单测都是这条路（要求 5：既有行为不能变）。
    /// </remarks>
    private async Task<ZipperAIQQ.Server.Channels.ProactiveSendCheck> CheckProactiveAsync(
        ScheduledTask task, CancellationToken ct)
    {
        if (_proactive is null)
        {
            return ZipperAIQQ.Server.Channels.ProactiveSendCheck.Ok;
        }

        return await _proactive
            .CheckAsync(task.Chat, ZipperAIQQ.Server.Channels.SendSemantics.Proactive, ct)
            .ConfigureAwait(false);
    }

    private static IReadOnlyList<MessageSegment> BuildSegments(ScheduledTask task)
    {
        var segments = new List<MessageSegment> { new TextSegment(task.Content) };

        if (!string.IsNullOrWhiteSpace(task.MentionUserId))
        {
            segments.Add(new MentionSegment(task.MentionUserId));
        }

        return segments;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");
}
