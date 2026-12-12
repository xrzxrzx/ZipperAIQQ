using ZipperAIQQ.Channel.Throttling;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 可卡住的时钟：记录"谁在等"，由测试决定什么时候放行。
/// </summary>
/// <remarks>
/// 专门用来证明 B5 要点 2（**锁内只算、锁外再等**）：
/// 如果等待发生在锁内，第二条消息根本进不到时钟这里（<see cref="WaitingCount"/> 会一直是 1）；
/// 只有等待在锁外，两条消息才会同时挂在时钟上。
/// </remarks>
internal sealed class GatedSendClock : ISendClock
{
    private readonly object _gate = new();
    private readonly List<TaskCompletionSource> _waiting = [];

    public DateTimeOffset UtcNow => new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    /// <summary>当前挂在这台时钟上的等待者数量。</summary>
    public int WaitingCount
    {
        get
        {
            lock (_gate)
            {
                return _waiting.Count;
            }
        }
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken ct = default)
    {
        if (delay <= TimeSpan.Zero)
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate)
        {
            _waiting.Add(tcs);
        }

        return tcs.Task;
    }

    /// <summary>放行所有等待者。</summary>
    public void ReleaseAll()
    {
        List<TaskCompletionSource> pending;

        lock (_gate)
        {
            pending = [.. _waiting];
            _waiting.Clear();
        }

        foreach (var tcs in pending)
        {
            tcs.TrySetResult();
        }
    }
}
