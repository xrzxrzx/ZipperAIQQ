using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Throttling;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 配额余量的只读快照（B5 复检挂账 ①）：数字必须与 limiter 的**真实行为**对得上。
/// </summary>
/// <remarks>
/// 全部用虚拟时钟推演，没有一处真 sleep。这组用例盯的核心是"两套算术不能分家"：
/// 快照说"现在能发"，真去 Reserve 就必须是零等待；快照说"要等 4.3 秒"，
/// Reserve 返回的等待就必须是 4.3 秒 —— 否则状态页会变成骗人的仪表盘。
/// </remarks>
public sealed class SendQuotaSnapshotTests
{
    /// <summary>14 条/分钟 ⇒ 每条间隔 60/14 ≈ 4285.7 毫秒。</summary>
    private const double PerTargetIntervalMs = 60_000.0 / 14;

    private const string GroupA = "qqbot:g10001";

    /// <summary>只看 per-target 两层：把全局间隔与冷却关掉，断言才不被"跨目标那本账"干扰。</summary>
    private static SendRateOptions BucketOnly() =>
        new() { GlobalIntervalMs = 0, CooldownMs = 0 };

    [Fact]
    public void Fresh_target_reports_the_configured_limits()
    {
        var limiter = new SendRateLimiter(new VirtualSendClock());

        var quota = limiter.Peek(new SendRateOptions(), GroupA);

        Assert.Equal(GroupA, quota.Target);
        Assert.Equal(14, quota.PerTargetPerMinute);
        Assert.Equal(800, quota.PerTargetPerDay);
        Assert.Equal(3, quota.Burst);

        Assert.Equal(0, quota.SentToday);
        Assert.Equal(800, quota.RemainingToday);
        Assert.Equal(14, quota.RemainingThisMinute);
        Assert.Equal(3, quota.BurstAvailable);
        Assert.Equal(TimeSpan.Zero, quota.NextSendIn);
        Assert.False(quota.IsDailyExhausted);
    }

    [Fact]
    public void Burst_available_falls_with_each_send_and_next_send_wait_matches_the_limiter()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);
        var options = BucketOnly();

        Assert.Equal(3, limiter.Peek(options, GroupA).BurstAvailable);

        // 突发 3 条：前三条零等待，桶里剩 2 / 1 / 0
        for (var expectedLeft = 2; expectedLeft >= 0; expectedLeft--)
        {
            Assert.Equal(TimeSpan.Zero, limiter.Reserve(options, GroupA).Wait);
            Assert.Equal(expectedLeft, limiter.Peek(options, GroupA).BurstAvailable);
        }

        // 突发用完之后：快照说"要等一个桶间隔"，limiter 的下一发**必须**是同一个数
        var pending = limiter.Peek(options, GroupA);
        var next = limiter.Reserve(options, GroupA);

        Assert.False(next.IsDenied);
        Assert.InRange(pending.NextSendIn.TotalMilliseconds, PerTargetIntervalMs - 1, PerTargetIntervalMs + 1);
        Assert.Equal(pending.NextSendIn, next.Wait);

        // 剩余时间窗内的条数只会变小，不会凭空变多
        Assert.True(pending.RemainingThisMinute is > 0 and <= 14);
    }

    [Fact]
    public void Peek_never_consumes_quota()
    {
        var limiter = new SendRateLimiter(new VirtualSendClock());
        var options = BucketOnly();

        // 读十遍：一次都不该记进账本（观测不是发送）
        for (var i = 0; i < 10; i++)
        {
            var quota = limiter.Peek(options, GroupA);
            Assert.Equal(0, quota.SentToday);
            Assert.Equal(3, quota.BurstAvailable);
        }

        // 证据：真发的时候仍然零等待（若 Peek 偷偷占过槽，这里会开始排队）
        Assert.Equal(TimeSpan.Zero, limiter.Reserve(options, GroupA).Wait);
    }

    [Fact]
    public void Daily_exhaustion_is_visible_before_the_rejection()
    {
        var clock = new VirtualSendClock();
        var limiter = new SendRateLimiter(clock);
        var options = new SendRateOptions
        {
            GlobalIntervalMs = 0,
            CooldownMs = 0,
            PerTargetPerMinute = 0,
            PerTargetPerDay = 2,
        };

        Assert.False(limiter.Reserve(options, GroupA).IsDenied);
        Assert.False(limiter.Reserve(options, GroupA).IsDenied);

        var quota = limiter.Peek(options, GroupA);
        Assert.Equal(2, quota.SentToday);
        Assert.Equal(0, quota.RemainingToday);
        Assert.True(quota.IsDailyExhausted);

        // 快照说"今天发不动了" ↔ 真发被拒，同一件事
        Assert.True(limiter.Reserve(options, GroupA).IsDenied);
    }

    [Fact]
    public void Disabled_layers_are_reported_as_unlimited()
    {
        var limiter = new SendRateLimiter(new VirtualSendClock());
        var options = new SendRateOptions { PerTargetPerMinute = 0, PerTargetPerDay = 0 };

        var quota = limiter.Peek(options, GroupA);

        // null ≠ 0：0 条表示"今天发不动了"，null 表示"这一层根本没开"
        Assert.Null(quota.RemainingToday);
        Assert.Null(quota.RemainingThisMinute);
        Assert.False(quota.IsDailyExhausted);
        Assert.Equal(3, quota.BurstAvailable);
    }

    [Fact]
    public void Cross_midnight_snapshot_folds_yesterdays_count_without_touching_state()
    {
        // 北京时间 2026-12-12 23:59 = UTC 15:59
        var clock = new VirtualSendClock(new DateTimeOffset(2026, 12, 12, 15, 59, 0, TimeSpan.Zero));
        var limiter = new SendRateLimiter(clock);
        var options = new SendRateOptions
        {
            GlobalIntervalMs = 0,
            CooldownMs = 0,
            PerTargetPerMinute = 0,
            PerTargetPerDay = 5,
        };

        limiter.Reserve(options, GroupA);
        limiter.Reserve(options, GroupA);
        Assert.Equal(3, limiter.Peek(options, GroupA).RemainingToday);

        clock.Advance(TimeSpan.FromMinutes(2));   // 跨到第二天

        var quota = limiter.Peek(options, GroupA);
        Assert.Equal(0, quota.SentToday);
        Assert.Equal(5, quota.RemainingToday);

        // 只读：这一发照常被允许（若 Peek 顺手滚了日期并改了记账，这里就会出现"多算一条"）
        Assert.False(limiter.Reserve(options, GroupA).IsDenied);
        Assert.Equal(1, limiter.Peek(options, GroupA).SentToday);
    }

    [Fact]
    public async Task Throttled_channel_exposes_the_same_numbers_as_the_limiter()
    {
        var clock = new VirtualSendClock();
        var channel = new ThrottledMessageChannel(
            new RecordingChannel(),
            optionsSource: null,
            BucketOnly(),
            clock);

        var before = await channel.GetQuotaAsync(GroupA);
        Assert.NotNull(before);
        Assert.Equal(3, before!.BurstAvailable);

        await channel.SendAsync(Message(), CancellationToken.None);
        await channel.SendAsync(Message(), CancellationToken.None);

        var after = await channel.GetQuotaAsync(GroupA);
        Assert.NotNull(after);
        Assert.Equal(2, after!.SentToday);
        // 突发 3 条用掉两条：还剩 1 条能立刻发（再往后就要按 60/14 秒排队）
        Assert.Equal(1, after.BurstAvailable);
        Assert.Equal(798, after.RemainingToday);
        Assert.True(after.BurstAvailable < before.BurstAvailable, "发了两条之后余量必须下降");
    }

    [Fact]
    public async Task Null_reader_reports_that_the_layer_is_missing()
    {
        // 没包节流层的装配里，"读不到"与"满额"是两件事：前者返回 null，界面才会显示未知
        Assert.Null(await NullSendQuotaReader.Instance.GetQuotaAsync(GroupA));
    }

    private static OutgoingMessage Message() => new()
    {
        Chat = new ChatRef { Platform = "qqbot", Type = ChatType.Group, Id = "10001" },
        Segments = [new TextSegment("hi")],
    };

    /// <summary>只数调用次数的内层通道（本组用例不关心实际发出去了什么）。</summary>
    private sealed class RecordingChannel : IMessageChannel
    {
        public string Platform => "qqbot";

        public ChannelCapabilities Capabilities => ChannelCapabilities.Text;

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SendAsync(OutgoingMessage message, CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
