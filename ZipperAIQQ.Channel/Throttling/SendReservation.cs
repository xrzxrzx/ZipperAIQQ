namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 一次发送的「预约结果」：要么告诉你等多久，要么给你一个**可读的拒绝原因**。
/// </summary>
/// <remarks>
/// <para>
/// 这张回执是「锁内只算、锁外再等」的关键：<see cref="SendRateLimiter.Reserve"/> 在锁内
/// 只做算术（算出该等多久），调用方拿到 <see cref="Wait"/> 之后再到锁外
/// <c>await</c>。这样 1.2 秒 × 5 条的等待不会把后到的消息堵在锁上。
/// </para>
/// <para>
/// <see cref="IsDenied"/> 为真时**什么都不用等** —— 额度已经用完了，等也没用，
/// 直接拿 <see cref="DenyReason"/> 回给上层（A-24：不长时间挂住工具调用）。
/// </para>
/// </remarks>
public readonly record struct SendReservation
{
    private SendReservation(TimeSpan wait, string? denyReason)
    {
        Wait = wait;
        DenyReason = denyReason;
    }

    /// <summary>需要等待的时间（0 = 立刻可发）。</summary>
    public TimeSpan Wait { get; }

    /// <summary>拒绝原因（<c>null</c> = 已获准发送）。</summary>
    public string? DenyReason { get; }

    /// <summary>是否被拒绝。</summary>
    public bool IsDenied => DenyReason is not null;

    /// <summary>获准发送，等 <paramref name="wait"/> 之后再发。</summary>
    public static SendReservation Allow(TimeSpan wait) =>
        new(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, null);

    /// <summary>拒绝：原因为给模型/人看的**可读中文**。</summary>
    public static SendReservation Reject(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(TimeSpan.Zero, reason);
    }
}
