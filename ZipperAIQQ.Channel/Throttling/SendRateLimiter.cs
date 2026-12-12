using ZipperAIQQ.Core.Time;

namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 发送闸门的**纯逻辑**部分：给定目标与参数，算出「这条该等多久」或「这条发不出去」。
/// </summary>
/// <remarks>
/// <para>
/// 不带任何 IO、不 <c>await</c>、不碰通道 —— 所以它能被单测直接按毫秒粒度推演
/// （跨零点、突发、跨目标隔离全都不用真 sleep）。
/// </para>
/// <para>
/// <b>核心是「预约时间戳」</b>（B5 要点 2）：以前是在锁里 <c>Task.Delay</c>，
/// 1.2 秒 × 5 条会把后到的消息堵在锁上十几秒。现在持锁只做算术、
/// 把「下一个可发时刻」推进到未来（<see cref="_nextGlobalAt"/> / 每目标的
/// <see cref="TargetState.TheoreticalArrivalAt"/>），锁外再 <c>await</c>。
/// 于是：同一目标严格串行（时间戳单调递增），跨目标互不等待。
/// </para>
/// <para>
/// <b>顺序</b>（B5 要点 1）是硬约束：先判每日额度（用尽了就直接拒绝，**不占全局时间轴**），
/// 再排全局间隔，最后排本目标桶。反过来会让「某个群今日额度用完」占住全局时间轴，
/// 别的群跟着一起卡。
/// </para>
/// <para>
/// <b>桶用 GCRA</b>（theoretical arrival time）：比"令牌数 + 补桶"少了浮点累计误差，
/// 而且天然表达突发容量 —— <c>突发 = 3</c> 就是容忍 2 个发送间隔的提前量，
/// 前 3 条立刻走，第 4 条起按 60/14 ≈ 4.3 秒一条排队。
/// </para>
/// <para>
/// <b>哪一层管全局、哪一层管自己</b>（别搞混，混了就是互相挤占）：
/// 全局间隔与冷却**对所有目标生效**（风控看的是同一个号）；
/// 令牌桶与每日额度**只管自己那一个目标** —— 一个群把桶用满，只会拖慢这个群。
/// 代价是「被桶推迟的那条」可能和别的目标的一条挨得比较近（不足一个全局间隔），
/// 这是有意的取舍：宁可偶发一次密集，也不让热闹的群把全站拖成秒级排队。
/// </para>
/// </remarks>
public sealed class SendRateLimiter
{
    /// <summary>目标状态超过这个数量就顺手清理一次（长期运行不是内存泄漏）。</summary>
    private const int PruneThreshold = 512;

    private readonly ISendClock _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, TargetState> _targets = new(StringComparer.Ordinal);

    /// <summary>全局下一个可发时刻（最小间隔的预约时间戳）。</summary>
    private DateTimeOffset _nextGlobalAt = DateTimeOffset.MinValue;

    /// <summary>冷却截止时刻。</summary>
    private DateTimeOffset _cooldownUntil = DateTimeOffset.MinValue;

    /// <summary>连续快发计数（撞上全局间隔才算）。</summary>
    private int _consecutive;

    public SendRateLimiter(ISendClock? clock = null) => _clock = clock ?? SystemSendClock.Instance;

    /// <summary>
    /// 为一次发送预约时间槽。
    /// </summary>
    /// <param name="options">当前生效参数（内部会归一化）。</param>
    /// <param name="target">目标键：用 <c>ChatRef.SessionId</c>（<c>qqbot:g…</c> / <c>qqbot:p…</c>）。</param>
    /// <returns>该等多久，或可读的拒绝原因。</returns>
    public SendReservation Reserve(SendRateOptions options, string target)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);

        var o = options.Normalize();
        var now = _clock.UtcNow;

        lock (_gate)
        {
            var state = GetState(target);

            // ① 每日额度：先判。用尽了直接拒绝 —— 不推进任何时间轴，
            //    否则「某个群今天聊爆了」会把它后面的全局时间槽占住，别的群全卡。
            RollDayIfNeeded(state, now);
            if (o.PerTargetPerDay > 0 && state.SentToday >= o.PerTargetPerDay)
            {
                return SendReservation.Reject(
                    $"该会话今日发送额度已用完（{o.PerTargetPerDay} 条/天，北京时间 0 点重置）");
            }

            // ② 全局最小间隔：撞上间隔 = 这次属于「快速连发」（与旧实现同口径）
            var globalSlot = now;
            if (o.GlobalIntervalMs > 0 && _nextGlobalAt > globalSlot)
            {
                globalSlot = _nextGlobalAt;
            }

            var wasThrottled = globalSlot > now;

            // ③ 冷却期：**全局**的（一次连发之后整个号都该歇），先歇够再说。
            //    它必须并进全局槽 —— 否则冷却期内排进来的每一条都会"同时"到点，
            //    四条消息在同一毫秒发出去，比不限速还像机器人。
            if (_cooldownUntil > globalSlot)
            {
                globalSlot = _cooldownUntil;
            }

            // 本目标桶只能在这之后继续往后推
            var slot = globalSlot;

            // ④ per-target 桶：算出该目标最早能发到哪一刻
            if (o.PerTargetPerMinute > 0)
            {
                var intervalMs = 60_000.0 / o.PerTargetPerMinute;
                var toleranceMs = intervalMs * Math.Max(0, o.Burst - 1);

                if (state.TheoreticalArrivalAt is { } arrival)
                {
                    var earliest = arrival.AddMilliseconds(-toleranceMs);
                    if (earliest > slot)
                    {
                        slot = earliest;
                    }
                }
            }

            // ⑤ 排太久了就别排：一条消息挂十分钟比直接失败更糟（A-24）
            var wait = slot - now;
            if (o.MaxQueueWaitMs > 0 && wait.TotalMilliseconds > o.MaxQueueWaitMs)
            {
                return SendReservation.Reject(
                    $"该会话发送排队已满（需等约 {Math.Round(wait.TotalSeconds)} 秒），这条没发出去");
            }

            // ── 到这里才算「真的占了一个槽」，开始记账 ──

            // 每日额度在**预约时**记：并发下两个发送不能同时看到"还剩 1 条"
            state.SentToday++;

            // 桶的预约时间戳向前推一个发送间隔
            if (o.PerTargetPerMinute > 0)
            {
                // ⚠️ 必须从「原时间戳与本次槽位的较大者」往前推，不能从 slot 直接推：
                //    burst 期内的前几条 slot 都是 now，若每次都从 now 推，时间戳永远攒不起来，
                //    突发额度就变成了"无限发"（这个坑是靠单测 ④ 抓出来的）。
                var from = state.TheoreticalArrivalAt is { } previous && previous > slot ? previous : slot;
                state.TheoreticalArrivalAt = from.AddMilliseconds(60_000.0 / o.PerTargetPerMinute);
            }

            // 全局时间轴只按「全局槽 + 间隔」推进，**不跟着本目标桶的推迟跑**：
            // 否则一个群把桶用满（往后排 4~8 秒），别的群会被一起推后 —— 那正是
            // 「一个目标挤占别处」的另一种形态。桶是每目标的事，只影响该目标自己。
            _nextGlobalAt = globalSlot.AddMilliseconds(Math.Max(0, o.GlobalIntervalMs));

            // ⑥ 连发计数 / 冷却
            if (wasThrottled)
            {
                _consecutive++;
                if (o.CooldownMs > 0 && _consecutive >= o.MaxConsecutive)
                {
                    _cooldownUntil = slot.AddMilliseconds(o.CooldownMs);
                    _consecutive = 0;
                }
            }
            else
            {
                // 节奏正常（两次之间有自然间隔）→ 不算连发，计数清零
                _consecutive = 0;
            }

            if (_targets.Count > PruneThreshold)
            {
                Prune(now);
            }

            return SendReservation.Allow(wait);
        }
    }

    private TargetState GetState(string target)
    {
        if (_targets.TryGetValue(target, out var state))
        {
            return state;
        }

        state = new TargetState();
        _targets[target] = state;
        return state;
    }

    /// <summary>跨北京时间 0 点：每日额度归零。</summary>
    /// <remarks>
    /// 用 <see cref="BeijingTime"/>（UTC+8 固定时区）而不是 <c>ToLocalTime()</c>：
    /// 部署机时区不可控，用本地时区会造出「开发机上对、服务器上差 8 小时」。
    /// </remarks>
    private static void RollDayIfNeeded(TargetState state, DateTimeOffset now)
    {
        var day = DateOnly.FromDateTime(BeijingTime.ToBeijing(now).DateTime);
        if (state.Day == day)
        {
            return;
        }

        state.Day = day;
        state.SentToday = 0;
    }

    /// <summary>清理早就过期的目标状态（只剩今天的额度计数还有意义）。</summary>
    private void Prune(DateTimeOffset now)
    {
        var horizon = now.AddHours(-1);
        var today = DateOnly.FromDateTime(BeijingTime.ToBeijing(now).DateTime);

        var stale = new List<string>();
        foreach (var (key, state) in _targets)
        {
            var idle = state.TheoreticalArrivalAt is null || state.TheoreticalArrivalAt < horizon;

            // 今天还有记账的留着：删了等于把额度偷回去
            if (idle && state.Day != today)
            {
                stale.Add(key);
            }
        }

        foreach (var key in stale)
        {
            _targets.Remove(key);
        }
    }

    /// <summary>单个目标的状态。</summary>
    private sealed class TargetState
    {
        /// <summary>桶的预约时间戳（下次最早可发的时刻）；<c>null</c> = 还没发过。</summary>
        public DateTimeOffset? TheoreticalArrivalAt { get; set; }

        /// <summary>当天已预约的条数。</summary>
        public int SentToday { get; set; }

        /// <summary>额度计数所属的北京时间日期。</summary>
        public DateOnly Day { get; set; }
    }
}
