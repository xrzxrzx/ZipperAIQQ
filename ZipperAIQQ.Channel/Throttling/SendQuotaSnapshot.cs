namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 某个目标的**配额余量快照**（只读观测，不占额度、不改任何记账）。
/// </summary>
/// <remarks>
/// <para>
/// 存在理由：B5 落地后 per-target 的桶与每日额度都活在 <see cref="SendRateLimiter"/> 里，
/// 但**外面看不见** —— 运维要回答「为什么这个群现在发不出去」只能靠日志里那句拒绝原因。
/// 本类型就是那个"看得见的账本"，由 <see cref="ISendQuotaReader"/> 交给上层。
/// </para>
/// <para>
/// <b>口径</b>（三个数字各有各的用途，别混着读）：
/// </para>
/// <list type="bullet">
///   <item><see cref="BurstAvailable"/>：**现在立刻**能发几条（令牌桶还剩多少突发额度）。</item>
///   <item><see cref="RemainingThisMinute"/>：**未来 60 秒窗口内**还能发几条（含需要排队的那种）。
///         <c>null</c> = 速率层关掉了（<c>PerTargetPerMinute = 0</c>），等于不限。</item>
///   <item><see cref="RemainingToday"/>：今日硬额度还剩几条；<c>null</c> = 每日额度层关掉了，
///         <c>0</c> = 今天已经发不动了（见 <see cref="IsDailyExhausted"/>）。</item>
/// </list>
/// <para>
/// ⚠️ <b>不含"未来才会触发的冷却"</b>：连发冷却（<c>MaxConsecutive</c> → <c>CooldownMs</c>）
/// 要"再连发 N 条"才会生效，那属于预测而不是现状。快照只反映**此刻已经生效**的限制
/// （全局最小间隔 / 已进入的冷却 / 桶 / 每日额度），所以它永远和"下一条真去发"的行为对得上。
/// </para>
/// </remarks>
public sealed record SendQuotaSnapshot
{
    /// <summary>目标键（<see cref="Models.ChatRef.SessionId"/> 口径，如 <c>qqbot:g…</c>）。</summary>
    public required string Target { get; init; }

    /// <summary>生效的「每目标每分钟条数」；<c>0</c> = 该层关闭。</summary>
    public required int PerTargetPerMinute { get; init; }

    /// <summary>生效的「每目标每天条数」；<c>0</c> = 不限每日额度。</summary>
    public required int PerTargetPerDay { get; init; }

    /// <summary>生效的突发容量（一轮允许连发几条不排队）。</summary>
    public required int Burst { get; init; }

    /// <summary>今天（北京时间）已预约出去的条数。</summary>
    public required int SentToday { get; init; }

    /// <summary>今日剩余条数；<c>null</c> = 每日额度层关闭（不限）。</summary>
    public required int? RemainingToday { get; init; }

    /// <summary>未来 60 秒内还能发几条；<c>null</c> = 速率层关闭（不限）。</summary>
    public required int? RemainingThisMinute { get; init; }

    /// <summary>立刻可发条数（<c>0</c> = 下一条必须排队等）。</summary>
    public required int BurstAvailable { get; init; }

    /// <summary>下一条最早可发还要等多久（<see cref="TimeSpan.Zero"/> = 立刻）。</summary>
    public required TimeSpan NextSendIn { get; init; }

    /// <summary>下一条最早可发的时刻（UTC，= 快照时刻 + <see cref="NextSendIn"/>）。</summary>
    public required DateTimeOffset NextSendAt { get; init; }

    /// <summary>今日额度是否已经用完（此时再发必然被拒，等也没用）。</summary>
    public bool IsDailyExhausted => RemainingToday == 0;
}
