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

            // ②③④ 全局最小间隔 + 冷却期 + per-target 桶：算「这条该在哪一刻发」。
            //    抽进 PlanSlot 是为了让**只读快照**（Peek）与真实预约**共用同一份算术** ——
            //    两份实现一旦分家，"状态里显示能发"与"真发时被排队"就会互相打脸。
            var plan = PlanSlot(o, state.TheoreticalArrivalAt, now, _nextGlobalAt, _cooldownUntil);
            var globalSlot = plan.GlobalSlot;
            var slot = plan.Slot;
            var wasThrottled = plan.WasThrottled;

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

    /// <summary>
    /// 读某目标的配额余量（**只读**：不占额度、不推进时间轴、不为该目标新建状态）。
    /// </summary>
    /// <param name="options">当前生效参数（内部会归一化）。</param>
    /// <param name="target">目标键（<see cref="Models.ChatRef.SessionId"/>）。</param>
    /// <remarks>
    /// <para>
    /// 数字的算法与 <see cref="Reserve"/> **共用** <see cref="PlanSlot"/> / <see cref="BurstAvailable"/>，
    /// 所以"快照说现在能发"与"真发时立刻返回"是同一件事，不会各说各话。
    /// </para>
    /// <para>
    /// 与 <see cref="Reserve"/> 的差异只有一处，且是刻意的：**跨零点不落库**。
    /// <see cref="Reserve"/> 会把 <see cref="TargetState.Day"/> 滚到新的一天，
    /// 而观测不能产生副作用 —— 这里只在读数时把"昨天的计数"折成 0（与滚完的结果同值）。
    /// </para>
    /// </remarks>
    public SendQuotaSnapshot Peek(SendRateOptions options, string target)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);

        var o = options.Normalize();
        var now = _clock.UtcNow;

        lock (_gate)
        {
            _targets.TryGetValue(target, out var state);

            // 跨零点：昨天的计数今天不算（只影响本方法的读数，不改 state）
            var sentToday = state is not null && state.Day == Today(now) ? state.SentToday : 0;

            var plan = PlanSlot(o, state?.TheoreticalArrivalAt, now, _nextGlobalAt, _cooldownUntil);
            var wait = plan.Slot - now;
            if (wait < TimeSpan.Zero)
            {
                wait = TimeSpan.Zero;
            }

            return new SendQuotaSnapshot
            {
                Target = target,
                PerTargetPerMinute = o.PerTargetPerMinute,
                PerTargetPerDay = o.PerTargetPerDay,
                Burst = o.Burst,
                SentToday = sentToday,
                RemainingToday = o.PerTargetPerDay > 0
                    ? Math.Max(0, o.PerTargetPerDay - sentToday)
                    : null,
                RemainingThisMinute = RemainingThisMinute(
                    o, state?.TheoreticalArrivalAt, plan.Slot, now),
                BurstAvailable = BurstAvailable(o, state?.TheoreticalArrivalAt, now, plan.Slot),
                NextSendIn = wait,
                NextSendAt = now.Add(wait),
            };
        }
    }

    /// <summary>
    /// 「这条该在哪一刻发」的纯算术（不记账、不读写状态以外的任何东西）。
    /// </summary>
    /// <param name="o">已归一化的参数。</param>
    /// <param name="arrival">该目标的桶时间戳（<c>null</c> = 还没发过）。</param>
    /// <param name="now">现在。</param>
    /// <param name="nextGlobalAt">全局下一个可发时刻。</param>
    /// <param name="cooldownUntil">冷却截止时刻。</param>
    /// <remarks>
    /// <para>
    /// 顺序是硬约束（B5 要点 1）：先全局间隔、再冷却、最后本目标桶 ——
    /// 反过来会让"某个群今日额度用完"或"桶排到 8 秒后"占住全局时间轴，别处跟着一起卡。
    /// </para>
    /// <para>
    /// <see cref="SlotPlan.WasThrottled"/> 用**全局槽**判断（与旧实现同口径）：
    /// 只有"撞上全局间隔"才算快速连发；被本目标桶推迟的那一条不算 ——
    /// 否则热闹的群会把全站的连发计数推满，冷却变成"别人说话我被罚站"。
    /// </para>
    /// </remarks>
    private static SlotPlan PlanSlot(
        SendRateOptions o,
        DateTimeOffset? arrival,
        DateTimeOffset now,
        DateTimeOffset nextGlobalAt,
        DateTimeOffset cooldownUntil)
    {
        var globalSlot = now;
        if (o.GlobalIntervalMs > 0 && nextGlobalAt > globalSlot)
        {
            globalSlot = nextGlobalAt;
        }

        var wasThrottled = globalSlot > now;

        // 冷却期是**全局**的（一次连发之后整个号都该歇），必须并进全局槽 ——
        // 否则冷却期内排进来的每一条都会"同时"到点，比不限速还像机器人。
        if (cooldownUntil > globalSlot)
        {
            globalSlot = cooldownUntil;
        }

        var slot = globalSlot;

        if (o.PerTargetPerMinute > 0 && arrival is { } at)
        {
            var intervalMs = 60_000.0 / o.PerTargetPerMinute;
            var toleranceMs = intervalMs * Math.Max(0, o.Burst - 1);

            var earliest = at.AddMilliseconds(-toleranceMs);
            if (earliest > slot)
            {
                slot = earliest;
            }
        }

        return new SlotPlan(globalSlot, slot, wasThrottled);
    }

    /// <summary>
    /// 立刻可发条数（= 桶里还剩几个突发额度）。
    /// </summary>
    /// <remarks>
    /// GCRA 下第 <c>k+1</c> 条立刻可发 ⇔ <c>TAT - tolerance + k × interval ≤ now</c>；
    /// 这里逐条数而不是写闭式解 —— 因为闭式解会被 <c>AddMilliseconds</c> 的 tick 取整
    /// 咬在边界上（差一条），而"状态页说能发、真发时却排队"正是要防的那种谎话。
    /// </remarks>
    private static int BurstAvailable(
        SendRateOptions o, DateTimeOffset? arrival, DateTimeOffset now, DateTimeOffset planSlot)
    {
        var burst = Math.Max(1, o.Burst);

        // 全局层（最小间隔 / 冷却）正把人挡在后面：此刻一条都立刻发不出去，
        // 桶里剩几个都不算数 —— 这正是"下一条必须等"的那个瞬间。
        if (planSlot > now)
        {
            return 0;
        }

        // 桶关了 / 还没发过：上限就是突发容量本身
        if (o.PerTargetPerMinute <= 0 || arrival is null)
        {
            return burst;
        }

        var intervalMs = 60_000.0 / o.PerTargetPerMinute;
        var toleranceMs = intervalMs * (burst - 1);

        // ⚠️ 用**同一套 AddMilliseconds 算术**逐条数，不写闭式解：
        //    闭式解在这里会被 tick 取整咬一口（`now - arrival + tolerance` 落在 -1e-6 上时，
        //    floor 会给出比真实少一条的结果），而"状态页显示 1 条能发、真发时却要排队"
        //    正是这组用例要防的那种谎话。循环上限是突发容量（个位数），不心疼。
        var cursor = arrival.Value;
        var count = 0;

        while (count < burst)
        {
            // 桶约束：与 PlanSlot 里那一行完全同源
            if (cursor.AddMilliseconds(-toleranceMs) > now)
            {
                break;
            }

            count++;

            // 这一条按"立刻发"占槽：桶时间戳从 max(原时间戳, 现在) 前推一个间隔（Reserve ④ 同式）
            var from = cursor > now ? cursor : now;
            cursor = from.AddMilliseconds(intervalMs);
        }

        return count;
    }

    /// <summary>
    /// 未来 60 秒窗口内还能发几条（含需排队的那几条）；<c>null</c> = 速率层关闭（不限）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 逐条模拟而不是给公式：全局间隔、冷却、桶是**三个不同量纲**的限制叠加，
    /// 闭式解容易漏掉某一种组合（<c>global 1.2s</c> 比 <c>60/14 ≈ 4.3s</c> 快时就该由桶说了算，
    /// 反过来也该由全局间隔说了算）。循环最多跑 <c>PerTargetPerMinute</c> 次，
    /// 量级是十几，观测路径上完全不必心疼。
    /// </para>
    /// <para>
    /// 同样**不预测"未来才会触发的连发冷却"**（见 <see cref="SendQuotaSnapshot"/> 的说明）。
    /// </para>
    /// </remarks>
    private static int? RemainingThisMinute(
        SendRateOptions o, DateTimeOffset? arrival, DateTimeOffset firstSlot, DateTimeOffset now)
    {
        if (o.PerTargetPerMinute <= 0)
        {
            return null;
        }

        var intervalMs = 60_000.0 / o.PerTargetPerMinute;
        var toleranceMs = intervalMs * Math.Max(0, o.Burst - 1);
        var horizon = now.AddMinutes(1);

        var slot = firstSlot;
        var count = 0;

        while (count < o.PerTargetPerMinute && slot < horizon)
        {
            count++;

            // 本条占槽后桶时间戳前推一个发送间隔（与 Reserve ④ 的公式一致：
            // 从「原时间戳与本次槽位的较大者」往前推，否则突发额度会退化成"无限发"）
            var from = arrival is { } previous && previous > slot ? previous : slot;
            arrival = from.AddMilliseconds(intervalMs);

            // 下一条最早可发 = max(桶约束, 全局间隔)；全局间隔为 0 时至少前进一个桶间隔，
            // 否则 while 会原地打转（那是条死循环，不是"不限速"）
            var bucketNext = arrival.Value.AddMilliseconds(-toleranceMs);
            var globalNext = slot.AddMilliseconds(Math.Max(0, o.GlobalIntervalMs));
            var next = bucketNext > globalNext ? bucketNext : globalNext;

            if (next <= slot)
            {
                next = slot.AddMilliseconds(intervalMs);
            }

            slot = next;
        }

        return count;
    }

    /// <summary>跨北京时间 0 点：每日额度归零。</summary>
    /// <remarks>
    /// 用 <see cref="BeijingTime"/>（UTC+8 固定时区）而不是 <c>ToLocalTime()</c>：
    /// 部署机时区不可控，用本地时区会造出「开发机上对、服务器上差 8 小时」。
    /// </remarks>
    private static void RollDayIfNeeded(TargetState state, DateTimeOffset now)
    {
        var day = Today(now);
        if (state.Day == day)
        {
            return;
        }

        state.Day = day;
        state.SentToday = 0;
    }

    /// <summary>「今天」的判据（北京时间）。</summary>
    /// <remarks>
    /// 只读路径（<see cref="Peek"/>）也要用同一个判据，否则"跨零点后快照说额度已重置、
    /// 而真发时还在按昨天的计数拒"这种鬼故事就会发生。
    /// </remarks>
    private static DateOnly Today(DateTimeOffset now) =>
        DateOnly.FromDateTime(BeijingTime.ToBeijing(now).DateTime);

    /// <summary>清理早就过期的目标状态（只剩今天的额度计数还有意义）。</summary>
    private void Prune(DateTimeOffset now)
    {
        var horizon = now.AddHours(-1);
        var today = Today(now);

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

    /// <summary>
    /// 一次「这条该在哪一刻发」的计算结果（<see cref="PlanSlot"/> 的返回值）。
    /// </summary>
    /// <param name="GlobalSlot">全局槽（全局间隔与冷却之后的时刻）。</param>
    /// <param name="Slot">最终槽位（再叠加本目标桶之后的时刻）。</param>
    /// <param name="WasThrottled">这次是否撞上了全局间隔（= 属于快速连发）。</param>
    private readonly record struct SlotPlan(
        DateTimeOffset GlobalSlot, DateTimeOffset Slot, bool WasThrottled);
}
