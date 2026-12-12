using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Throttling;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// B5 通道层：拒绝要可读、等待要在锁外、参数改完立即生效。
/// </summary>
public sealed class ThrottledMessageChannelRateLimitTests
{
    private sealed class RecordingChannel : IMessageChannel
    {
        public int Calls { get; private set; }

        public string Platform => "qqbot";

        public ChannelCapabilities Capabilities => ChannelCapabilities.Text;

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SendAsync(OutgoingMessage message, CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class MutableOptionsSource : ISendRateOptionsSource
    {
        public SendRateOptions Options { get; set; } = new();

        public Task<SendRateOptions> GetAsync(CancellationToken ct = default) => Task.FromResult(Options);
    }

    private static OutgoingMessage Message(string groupId = "10001") => new()
    {
        Chat = new ChatRef { Platform = "qqbot", Type = ChatType.Group, Id = groupId },
        Segments = [new TextSegment("hi")],
    };

    [Fact]
    public async Task Denied_send_raises_readable_failure_and_never_calls_inner()
    {
        var inner = new RecordingChannel();
        var clock = new VirtualSendClock();
        var channel = new ThrottledMessageChannel(
            inner,
            optionsSource: null,
            new SendRateOptions { GlobalIntervalMs = 0, PerTargetPerMinute = 0, PerTargetPerDay = 1 },
            clock);

        await channel.SendAsync(Message(), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<ChannelSendFailedException>(
            () => channel.SendAsync(Message(), CancellationToken.None));

        // 可读原因直接进 Message：SendMessageTool 会把它原样回给模型（A-24）
        Assert.Contains("该会话今日发送额度已用完", ex.Message);
        Assert.Equal(1, inner.Calls);

        // 被拒的那一条**不该**产生任何等待（等也没用）
        Assert.Empty(clock.Delays);
    }

    [Fact]
    public async Task Waiting_happens_outside_the_lock()
    {
        var inner = new RecordingChannel();
        var clock = new GatedSendClock();

        // 每分钟 1 条、突发 1：第 2、3 条都必须等（60 秒 / 120 秒）
        var options = new SendRateOptions
        {
            GlobalIntervalMs = 0,
            CooldownMs = 0,
            PerTargetPerMinute = 1,
            Burst = 1,
            MaxQueueWaitMs = 0,   // 这个用例不测上限
        };

        var channel = new ThrottledMessageChannel(inner, optionsSource: null, options, clock);

        await channel.SendAsync(Message(), CancellationToken.None);   // 第一条不排队

        var second = channel.SendAsync(Message(), CancellationToken.None);
        var third = channel.SendAsync(Message(), CancellationToken.None);

        // 两条都被卡在时钟上 = 等待期间没有持锁（锁内等待的话第三条会卡在锁上，这里只会是 1）
        await WaitUntilAsync(() => clock.WaitingCount == 2);

        clock.ReleaseAll();
        await Task.WhenAll(second, third);

        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task Options_are_reread_every_send_so_runtime_changes_apply_immediately()
    {
        var inner = new RecordingChannel();
        var clock = new VirtualSendClock();
        var source = new MutableOptionsSource
        {
            Options = new SendRateOptions { GlobalIntervalMs = 0, PerTargetPerMinute = 0, PerTargetPerDay = 0 },
        };

        var channel = new ThrottledMessageChannel(inner, source, source.Options, clock);

        await channel.SendAsync(Message("10001"), CancellationToken.None);
        Assert.Empty(clock.Delays);   // 间隔 0：第一条不用等

        // 不重建通道、不重启：只改参数来源（等价于客户端保存了新的运行参数）
        source.Options = new SendRateOptions
        {
            GlobalIntervalMs = 5_000,
            PerTargetPerMinute = 0,
            PerTargetPerDay = 0,
        };

        // 第一条走的是"上一条已经排好的时间轴"（上一步间隔是 0，所以不用等），
        // 从第二条开始才吃新的 5 秒间隔 —— 这正是"新参数立刻生效"的含义
        await channel.SendAsync(Message("10002"), CancellationToken.None);
        await channel.SendAsync(Message("10003"), CancellationToken.None);

        Assert.Single(clock.Delays);
        Assert.Equal(5_000, clock.Delays[0].TotalMilliseconds, precision: 3);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task Legacy_constructor_keeps_interval_only_behaviour()
    {
        var inner = new RecordingChannel();
        var clock = new VirtualSendClock();

        // 老三键构造：per-target 两层是关掉的，所以 12 条不会被"每日/每分钟"拦
        var channel = new ThrottledMessageChannel(inner, minIntervalMs: 1_000, maxConsecutive: 10, cooldownMs: 0, clock);

        for (var i = 0; i < 12; i++)
        {
            await channel.SendAsync(Message(), CancellationToken.None);
        }

        Assert.Equal(12, inner.Calls);

        // 12 条里只有后 11 条需要等（第一条立刻发），每条都正好等一个 1 秒间隔
        Assert.Equal(11, clock.Delays.Count);
        Assert.All(clock.Delays, d => Assert.Equal(1_000, d.TotalMilliseconds, precision: 3));
    }

    [Fact]
    public async Task Zeroed_options_send_immediately()
    {
        var inner = new RecordingChannel();
        var clock = new VirtualSendClock();

        var options = new SendRateOptions
        {
            GlobalIntervalMs = 0,
            CooldownMs = 0,
            PerTargetPerMinute = 0,
            PerTargetPerDay = 0,
        };

        var channel = new ThrottledMessageChannel(inner, optionsSource: null, options, clock);

        for (var i = 0; i < 5; i++)
        {
            await channel.SendAsync(Message(), CancellationToken.None);
        }

        Assert.Equal(5, inner.Calls);
        Assert.All(clock.Delays, d => Assert.Equal(TimeSpan.Zero, d));
    }

    /// <summary>轮询等条件成立（不真 sleep 长间隔；最多 2 秒）。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);

        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException("等待条件成立超时（实现可能把等待放进了锁里）");
            }

            await Task.Delay(10);
        }
    }
}
