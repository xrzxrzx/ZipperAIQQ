using ZipperAIQQ.Channel.Throttling;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// B5 发送闸门的纯逻辑：全局间隔 / per-target 桶 / 每日额度 / 突发 / 冷却。
/// </summary>
/// <remarks>
/// 全部用虚拟时钟推演，**没有一处真 sleep**。每个用例的注释标了它对应的验收项
/// （A-19~A-24）或 G5 的实现要点。
/// </remarks>
public sealed class SendRateLimiterTests
{
    /// <summary>14 条/分钟 ⇒ 每条间隔 60/14 ≈ 4285.7 毫秒。</summary>
    private const double PerTargetIntervalMs = 60_000.0 / 14;

    private const string GroupA = "qqbot:g10001";
    private const string GroupB = "qqbot:g20002";

    private static SendRateOptions Defaults() => new();

    // ── ① 全局间隔 + per-target 桶联合生效（A-19 / A-23）──

    [Fact]
    public void Global_interval_spaces_a_burst_even_when_the_bucket_allows_it()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        // 一轮 5 条（B5 之后 Long 预算正好 5 条）
        var waits = Enumerable.Range(0, 5)
            .Select(_ => limiter.Reserve(Defaults(), GroupA).Wait.TotalMilliseconds)
            .ToArray();

        Assert.Equal(0, waits[0], precision: 3);        // 第一条立刻走
        Assert.Equal(1_200, waits[1], precision: 3);    // 之后按 1.2 秒铺开
        Assert.Equal(2_400, waits[2], precision: 3);
        // 突发 3 条用完之后，桶开始接管：第 4 条排到 60/14 ≈ 4.3 秒，第 5 条 8.6 秒
        // （1.2 秒的全局间隔已经不足以满足 14 条/分钟，两者是"取更慢的那个"）
        Assert.Equal(PerTargetIntervalMs, waits[3], precision: 1);
        Assert.Equal(PerTargetIntervalMs * 2, waits[4], precision: 1);
    }

    [Fact]
    public void Bucket_throttles_when_the_global_interval_is_off()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        var options = Defaults() with { GlobalIntervalMs = 0, CooldownMs = 0 };

        var waits = Enumerable.Range(0, 5)
            .Select(_ => limiter.Reserve(options, GroupA).Wait.TotalMilliseconds)
            .ToArray();

        // 突发 3 条：前三条例外，第四起来按 60/14 排队
        Assert.Equal(0, waits[0], precision: 3);
        Assert.Equal(0, waits[1], precision: 3);
        Assert.Equal(0, waits[2], precision: 3);
        // 时间戳累加会有 tick 级取整，别用"精确到小数第 3 位"卡它
        Assert.InRange(waits[3], PerTargetIntervalMs - 1, PerTargetIntervalMs + 1);
        Assert.InRange(waits[4], PerTargetIntervalMs * 2 - 2, PerTargetIntervalMs * 2 + 1);
    }

    // ── ② 跨目标互不挤占（A-20）──

    [Fact]
    public void A_busy_target_does_not_delay_another_target()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        // 全局间隔关掉，只看"桶是不是各算各的"
        var options = Defaults() with { GlobalIntervalMs = 0, CooldownMs = 0 };

        for (var i = 0; i < 4; i++)
        {
            limiter.Reserve(options, GroupA);
        }

        var waitForA = limiter.Reserve(options, GroupA).Wait;
        var waitForB = limiter.Reserve(options, GroupB).Wait;

        Assert.True(waitForA > TimeSpan.Zero, "A 已经把突发用完了，这一发必须排队");
        Assert.Equal(TimeSpan.Zero, waitForB);   // B 是另一本账：一秒都不用等
    }

    [Fact]
    public void Denied_target_does_not_consume_a_global_slot()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        var options = Defaults() with { PerTargetPerDay = 1 };

        Assert.False(limiter.Reserve(options, GroupA).IsDenied);   // 占掉今天唯一的额度
        clock.Advance(TimeSpan.FromSeconds(2));                    // 让全局间隔过去

        var denied = limiter.Reserve(options, GroupA);
        Assert.True(denied.IsDenied);
        Assert.Contains("额度已用完", denied.DenyReason);

        // B5 要点 1：被拒的那一发**不该**占住全局时间轴，别处照常发
        Assert.Equal(TimeSpan.Zero, limiter.Reserve(options, GroupB).Wait);
    }

    // ── ③ 每日额度跨北京时间零点重置 ──

    [Fact]
    public void Daily_quota_resets_at_beijing_midnight()
    {
        // 北京时间 2026-12-12 23:59 = UTC 15:59
        var clock = new VirtualSendClock(new DateTimeOffset(2026, 12, 12, 15, 59, 0, TimeSpan.Zero));
        var limiter = new SendRateLimiter(clock);

        var options = Defaults() with { PerTargetPerDay = 2, PerTargetPerMinute = 0, GlobalIntervalMs = 0 };

        Assert.False(limiter.Reserve(options, GroupA).IsDenied);
        Assert.False(limiter.Reserve(options, GroupA).IsDenied);
        Assert.True(limiter.Reserve(options, GroupA).IsDenied);

        // 跨过 00:00（北京时间）之后额度归零
        clock.Advance(TimeSpan.FromMinutes(2));

        var afterMidnight = limiter.Reserve(options, GroupA);
        Assert.False(afterMidnight.IsDenied);
    }

    [Fact]
    public void Utc_midnight_does_not_reset_the_quota()
    {
        // 北京时间 2026-12-13 02:00 = UTC 18:00（已经跨了 UTC 零点，但北京时间的"今天"还是 13 号）
        var clock = new VirtualSendClock(new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero));
        var limiter = new SendRateLimiter(clock);

        var options = Defaults() with { PerTargetPerDay = 1, PerTargetPerMinute = 0, GlobalIntervalMs = 0 };

        Assert.False(limiter.Reserve(options, GroupA).IsDenied);

        clock.Advance(TimeSpan.FromHours(7));   // 跨过 UTC 零点（北京时间已到 09:00，仍是 13 号）

        // 还在同一个北京日期 → 额度仍然用尽（如果按 UTC 算就会错误地重置，这个用例专门盯它）
        Assert.True(limiter.Reserve(options, GroupA).IsDenied);
    }

    // ── ④ 突发容量 ──

    /// <remarks>
    /// 期望值是 <c>burst</c> 决定的**条数**（前 burst 条立刻走、第 burst+1 条开始排队），
    /// 不是"每条都等 0"——原来三组 <c>[InlineData(n, 0)]</c> 的期望值全 0，
    /// 等于同一个用例跑三遍，突发容量这个旋钮其实没被验到。
    /// </remarks>
    [Theory]
    [InlineData(1)]   // 突发 1：第二发就要等一个间隔
    [InlineData(2)]
    [InlineData(3)]
    public void Burst_capacity_controls_how_many_go_immediately(int burst)
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        var options = Defaults() with
        {
            GlobalIntervalMs = 0,
            CooldownMs = 0,
            Burst = burst,
        };

        for (var i = 0; i < burst; i++)
        {
            // 前 burst 条都在"提前量"以内 → 一条都不用等
            Assert.Equal(0, limiter.Reserve(options, GroupA).Wait.TotalMilliseconds, precision: 3);
        }

        // 第 burst+1 条开始必须排队
        Assert.Equal(
            PerTargetIntervalMs,
            limiter.Reserve(options, GroupA).Wait.TotalMilliseconds,
            precision: 3);
    }

    // ── ⑤ 预约时间戳：同一目标严格串行、跨目标互不排队 ──

    [Fact]
    public void Reservations_for_one_target_are_strictly_increasing()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        // 排队上限关掉（0 = 不限）：这个用例要看的是"时刻严格递增"，不是"什么时候开始拒绝"
        var options = Defaults() with { MaxQueueWaitMs = 0 };

        var waits = Enumerable.Range(0, 12)
            .Select(_ => limiter.Reserve(options, GroupA).Wait)
            .ToList();

        for (var i = 1; i < waits.Count; i++)
        {
            Assert.True(
                waits[i] > waits[i - 1],
                $"第 {i + 1} 条的预约时刻必须晚于前一条（严格串行），实际 {waits[i - 1]} → {waits[i]}");
        }
    }

    [Fact]
    public void Cooldown_after_fast_burst_still_keeps_reservations_serial()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        var options = Defaults() with { MaxQueueWaitMs = 0 };

        var waits = Enumerable.Range(0, 8)
            .Select(_ => limiter.Reserve(options, GroupA).Wait.TotalMilliseconds)
            .ToArray();

        // 连发 4 条之后进 15 秒冷却；冷却期里排进来的每一条也必须**各占一个时刻**
        // （早期版本的坑：冷却被当成"统一地板"，四条消息会在同一毫秒同时发出）
        Assert.Contains(waits, w => w >= 15_000);

        for (var i = 1; i < waits.Length; i++)
        {
            Assert.True(waits[i] > waits[i - 1], $"冷却期内的预约也必须递增，实际 {waits[i - 1]} → {waits[i]}");
        }
    }

    [Fact]
    public void Cross_target_reservations_are_independent_when_global_interval_is_off()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        var options = Defaults() with { GlobalIntervalMs = 0, CooldownMs = 0 };

        // 两个目标交替预约：各自都该享受自己的突发额度（互不排队）
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(TimeSpan.Zero, limiter.Reserve(options, GroupA).Wait);
            Assert.Equal(TimeSpan.Zero, limiter.Reserve(options, GroupB).Wait);
        }

        // 第 4 条各自都要等 —— 而且是各等各的（同一档等待，不是叠加）
        var nextA = limiter.Reserve(options, GroupA).Wait;
        var nextB = limiter.Reserve(options, GroupB).Wait;

        Assert.Equal(PerTargetIntervalMs, nextA.TotalMilliseconds, precision: 3);
        Assert.Equal(PerTargetIntervalMs, nextB.TotalMilliseconds, precision: 3);
    }

    // ── A-24：池空时给可读失败，不长时间挂住 ──

    [Fact]
    public void Queue_cap_rejects_instead_of_hanging()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        var options = Defaults() with
        {
            GlobalIntervalMs = 0,
            CooldownMs = 0,
            PerTargetPerMinute = 1,     // 每分钟 1 条 ⇒ 60 秒才挪一格
            Burst = 1,
            MaxQueueWaitMs = 20_000,    // 只愿意等 20 秒
        };

        Assert.False(limiter.Reserve(options, GroupA).IsDenied);

        var rejected = limiter.Reserve(options, GroupA);
        Assert.True(rejected.IsDenied);
        Assert.Contains("排队已满", rejected.DenyReason);
    }

    [Fact]
    public void Denied_send_reports_a_readable_reason()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        var limited = Defaults() with
        {
            PerTargetPerDay = 1,
            PerTargetPerMinute = 0,
            GlobalIntervalMs = 0,
        };

        Assert.False(limiter.Reserve(limited, GroupB).IsDenied);
        var denied = limiter.Reserve(limited, GroupB);
        Assert.True(denied.IsDenied);
        Assert.Contains("该会话今日发送额度已用完", denied.DenyReason);
        Assert.Contains("北京时间 0 点重置", denied.DenyReason);
    }

    // ── ⑥ 显式设过老三键的部署：行为不变（per-target 关掉就只剩老三键那层）──

    [Fact]
    public void Options_with_per_target_layers_off_behave_like_the_old_throttle()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);

        var options = new SendRateOptions
        {
            GlobalIntervalMs = 300,      // 旧默认
            MaxConsecutive = 10,
            CooldownMs = 10_000,
            PerTargetPerMinute = 0,      // per-target 两层显式关闭
            PerTargetPerDay = 0,
        };

        var waits = Enumerable.Range(0, 20)
            .Select(_ => limiter.Reserve(options, GroupA).Wait.TotalMilliseconds)
            .ToArray();

        Assert.Equal(0, waits[0], precision: 3);
        Assert.Equal(300, waits[1], precision: 3);

        // 10 条之后冷却 10 秒 —— 与旧实现的"连发 10 条歇 10 秒"一致
        Assert.Contains(waits, w => w >= 10_000);
    }
}
