using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Throttling;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// P1-2：**同一目标严格串行**不能只剩"排队时刻"——发送期间也必须互斥（跨目标仍并行）。
/// </summary>
/// <remarks>
/// <para>
/// 用 <see cref="BlockingChannel"/> 把内层发送卡住（等价于 QQ 单条 205~512ms、发图 1.2 秒），
/// 再配 <see cref="VirtualSendClock"/> 把"排队"这一步变成零成本 ——
/// 于是**唯一**还可能挡住第二条的东西只剩下发送锁，用例才有区分力。
/// </para>
/// <para>
/// 关键断言是 <see cref="BlockingChannel.PeakInFlight"/>：它就是"同时在飞的最大条数"。
/// 锁被删掉时同目标会变成 2，这个用例会红；跨目标被误锁成全局锁时它只能到 1，也会红。
/// </para>
/// </remarks>
public sealed class ThrottledMessageChannelSendGateTests
{
    private sealed class BlockingChannel : IMessageChannel
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _inFlight;
        private int _started;
        private int _peakInFlight;

        public string Platform => "qqbot";

        public ChannelCapabilities Capabilities => ChannelCapabilities.Text;

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        /// <summary>进到内层发送的条数（无论有没有发完）。</summary>
        public int Started
        {
            get
            {
                lock (_gate)
                {
                    return _started;
                }
            }
        }

        /// <summary>同时在飞的最大条数（= 1 表示真的串行）。</summary>
        public int PeakInFlight
        {
            get
            {
                lock (_gate)
                {
                    return _peakInFlight;
                }
            }
        }

        public async Task SendAsync(OutgoingMessage message, CancellationToken ct)
        {
            lock (_gate)
            {
                _started++;
                _inFlight++;
                _peakInFlight = Math.Max(_peakInFlight, _inFlight);
            }

            try
            {
                // 卡在这里 = "这条还在平台上飞"
                await _release.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _inFlight--;
                }
            }
        }

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        /// <summary>放行所有卡住的内层发送。</summary>
        public void Release() => _release.TrySetResult();
    }

    private sealed class ThrowOnceChannel : IMessageChannel
    {
        public int Calls { get; private set; }

        public string Platform => "qqbot";

        public ChannelCapabilities Capabilities => ChannelCapabilities.Text;

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SendAsync(OutgoingMessage message, CancellationToken ct)
        {
            Calls++;
            return Calls == 1
                ? Task.FromException(new ChannelSendFailedException("qqbot", "boom"))
                : Task.CompletedTask;
        }

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private static OutgoingMessage Message(string id, ChatType type = ChatType.Private) => new()
    {
        Chat = new ChatRef { Platform = "qqbot", Type = type, Id = id },
        Segments = [new TextSegment("hi")],
    };

    /// <summary>参数全零：排队与等待都不拦，只剩发送锁在起作用。</summary>
    private static ThrottledMessageChannel NewChannel(IMessageChannel inner, ISendClock clock) =>
        new(
            inner,
            optionsSource: null,
            new SendRateOptions
            {
                GlobalIntervalMs = 0,
                CooldownMs = 0,
                PerTargetPerMinute = 0,
                PerTargetPerDay = 0,
            },
            clock);

    [Fact]
    public async Task Same_target_second_send_waits_until_the_first_one_finishes()
    {
        var inner = new BlockingChannel();
        var channel = NewChannel(inner, new VirtualSendClock());

        var first = channel.SendAsync(Message("10001"), CancellationToken.None);
        await WaitUntilAsync(() => inner.Started == 1);

        // 同目标第二条：预约时刻过了、等待是 0，所以这里**只有发送锁**可能挡住它
        var second = channel.SendAsync(Message("10001"), CancellationToken.None);

        // 给它足够时间跑到锁前：没有锁的话此刻它已经进内层了
        await Task.Delay(300);

        Assert.False(second.IsCompleted, "内层还在发，同目标的第二条不该发完");
        Assert.Equal(1, inner.Started);
        Assert.Equal(1, inner.PeakInFlight);

        inner.Release();
        await Task.WhenAll(first, second);

        Assert.Equal(2, inner.Started);
        Assert.Equal(1, inner.PeakInFlight);   // 全程没有重叠 = 真串行
    }

    [Fact]
    public async Task Different_targets_still_send_concurrently()
    {
        var inner = new BlockingChannel();
        var channel = NewChannel(inner, new VirtualSendClock());

        var first = channel.SendAsync(Message("10001"), CancellationToken.None);
        await WaitUntilAsync(() => inner.Started == 1);

        // 另一个目标：不该被前一条的发送锁挡住（锁是 per-target 的，不是全局的）
        var second = channel.SendAsync(Message("20002"), CancellationToken.None);
        await WaitUntilAsync(() => inner.Started == 2);

        Assert.Equal(2, inner.PeakInFlight);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        inner.Release();
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task Group_and_private_targets_use_different_gates()
    {
        var inner = new BlockingChannel();
        var channel = NewChannel(inner, new VirtualSendClock());

        // 同一个 Id、不同类型 = 两个不同会话（SessionId 的 g/p 前缀不同）
        var privateOne = channel.SendAsync(Message("10001", ChatType.Private), CancellationToken.None);
        await WaitUntilAsync(() => inner.Started == 1);

        var groupOne = channel.SendAsync(Message("10001", ChatType.Group), CancellationToken.None);
        await WaitUntilAsync(() => inner.Started == 2);

        Assert.Equal(2, inner.PeakInFlight);

        inner.Release();
        await Task.WhenAll(privateOne, groupOne);
    }

    [Fact]
    public async Task Failure_does_not_leave_the_send_gate_held()
    {
        var inner = new ThrowOnceChannel();
        var channel = NewChannel(inner, new VirtualSendClock());

        await Assert.ThrowsAsync<ChannelSendFailedException>(
            () => channel.SendAsync(Message("10001"), CancellationToken.None));

        // 锁漏掉的话这次会永远挂着 —— 用超时把它变成失败而不是卡死整轮测试
        await channel.SendAsync(Message("10001"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, inner.Calls);
    }

    /// <summary>轮询等条件成立（最多 5 秒）；超时信息指向"实现可能没按预期加锁"。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);

        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException("等待条件成立超时（发送锁的实现可能没按预期工作）");
            }

            await Task.Delay(10);
        }
    }
}
