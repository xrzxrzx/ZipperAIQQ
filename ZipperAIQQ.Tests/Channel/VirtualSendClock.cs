using ZipperAIQQ.Channel.Throttling;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 虚拟时钟：<see cref="DelayAsync"/> 立刻返回并把"现在"推进过去。
/// </summary>
/// <remarks>
/// B5 之后的等待是"1.2 秒 × N 条"，真 sleep 跑一遍要十几秒。
/// 用虚拟时钟之后，几十条消息的事件序列也是毫秒级跑完，而且**完全确定**（没有调度抖动）。
/// </remarks>
internal sealed class VirtualSendClock : ISendClock
{
    private readonly List<TimeSpan> _delays = [];

    public VirtualSendClock(DateTimeOffset? start = null) =>
        Now = start ?? new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    /// <summary>当前时刻（可读可写）。</summary>
    public DateTimeOffset Now { get; private set; }

    /// <summary>被请求过的等待（按顺序）。</summary>
    public IReadOnlyList<TimeSpan> Delays => _delays;

    public DateTimeOffset UtcNow => Now;

    public Task DelayAsync(TimeSpan delay, CancellationToken ct = default)
    {
        _delays.Add(delay);

        if (delay > TimeSpan.Zero)
        {
            Now += delay;
        }

        return Task.CompletedTask;
    }

    /// <summary>手动推进时间（模拟"两条消息之间隔了一会儿"）。</summary>
    public void Advance(TimeSpan by) => Now += by;

    /// <summary>直接跳到某一刻（跨零点用）。</summary>
    public void SetNow(DateTimeOffset at) => Now = at;
}
