namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 节流层用的时间源：**读现在几点 + 等一段时间**。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不用 <c>DateTimeOffset.UtcNow</c> + <c>Task.Delay</c> 直接写：
/// B5 之后一次等待可能是 1.2 秒 × N 条，单测要是真 sleep，跑一遍就十几秒。
/// 把「时间」抽出来之后，测试用一份**虚拟时钟**（推进 Now 的同时把等待立刻完成），
/// 跑完几十条消息的事件序列也是毫秒级。
/// </para>
/// <para>
/// 只抽这两件事（而不是整个 <c>TimeProvider</c>）：节流层不需要定时器回调，
/// 需要的是「现在」和「等」——两个方法的接口比一整套调度器更好读、也更好伪。
/// </para>
/// </remarks>
public interface ISendClock
{
    /// <summary>当前时刻（UTC）。</summary>
    DateTimeOffset UtcNow { get; }

    /// <summary>等待一段时间；非正数立刻返回。</summary>
    Task DelayAsync(TimeSpan delay, CancellationToken ct = default);
}

/// <summary>默认实现：真实时钟（UTC 时间 + <see cref="Task.Delay(TimeSpan, CancellationToken)"/>）。</summary>
public sealed class SystemSendClock : ISendClock
{
    /// <summary>无状态，可直接共享。</summary>
    public static SystemSendClock Instance { get; } = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public Task DelayAsync(TimeSpan delay, CancellationToken ct = default) =>
        delay > TimeSpan.Zero ? Task.Delay(delay, ct) : Task.CompletedTask;
}
