namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 发送限速的全部参数（迁移方案 G5 / B5）。
/// </summary>
/// <remarks>
/// <para>
/// 三层闸门，缺一层都会漏：
/// ① <b>全局最小间隔</b>（<see cref="GlobalIntervalMs"/>）—— 平滑同一个 QQ 号的整体发信速率；
/// ② <b>per-target 令牌桶</b>（<see cref="PerTargetPerMinute"/> + <see cref="Burst"/>）——
///    官方按群/按人限速（20 qpm），只看全局会被单个热门群吃满额度；
/// ③ <b>连发冷却</b>（<see cref="MaxConsecutive"/> + <see cref="CooldownMs"/>）——
///    防「一轮刷十几条」这种最像机器人的形态。
/// </para>
/// <para>
/// 另有 <see cref="PerTargetPerDay"/> 每日硬额度（官方 1000 条/天，这里取 80%）。
/// 额度用完**不排队等**：直接给可读失败（A-24），否则一条消息能挂十分钟。
/// </para>
/// <para>
/// 所有值都可配（<c>limits.*</c> / 运行期 <c>send.*</c>），默认值即 G5 拍板值。
/// <b>0 表示关闭该层闸门</b>（每日额度 / 每分钟桶可整层关掉；全局间隔为 0 = 不限间隔）。
/// </para>
/// </remarks>
public sealed record SendRateOptions
{
    /// <summary>G5 拍板默认值（改这里要同步 NumericSettingsSchema 的 default）。</summary>
    public const int DefaultGlobalIntervalMs = 1_200;

    /// <summary>默认连发上限（条）。</summary>
    public const int DefaultMaxConsecutive = 4;

    /// <summary>默认冷却时长（毫秒）。</summary>
    public const int DefaultCooldownMs = 15_000;

    /// <summary>默认 per-target 每分钟条数。</summary>
    public const int DefaultPerTargetPerMinute = 14;

    /// <summary>默认 per-target 每日条数。</summary>
    public const int DefaultPerTargetPerDay = 800;

    /// <summary>默认突发容量（条）。</summary>
    public const int DefaultBurst = 3;

    /// <summary>
    /// 排队等待上限（毫秒）：超过就直接给可读失败，不把一条消息挂几分钟。
    /// </summary>
    /// <remarks>
    /// 为什么是 30 秒而不是"排多久都行"：一轮 5 条 × 1.2 秒 ≈ 6 秒本来就要等，
    /// 再叠一次 15 秒冷却也就 21 秒 —— 30 秒足够覆盖正常回合，又能在真出问题
    /// （配额/桶配得离谱）时及时给可读失败，而不是让工具调用挂在那里（A-24）。
    /// </remarks>
    public const int DefaultMaxQueueWaitMs = 30_000;

    /// <summary>全局最短发送间隔（毫秒，跨所有目标共享）。</summary>
    public int GlobalIntervalMs { get; init; } = DefaultGlobalIntervalMs;

    /// <summary>连续快发到多少条后进入冷却。</summary>
    public int MaxConsecutive { get; init; } = DefaultMaxConsecutive;

    /// <summary>冷却时长（毫秒）。</summary>
    public int CooldownMs { get; init; } = DefaultCooldownMs;

    /// <summary>单个目标每分钟最多几条（令牌桶速率）。</summary>
    public int PerTargetPerMinute { get; init; } = DefaultPerTargetPerMinute;

    /// <summary>单个目标每天最多几条（北京时间 0 点重置）。</summary>
    public int PerTargetPerDay { get; init; } = DefaultPerTargetPerDay;

    /// <summary>突发容量：一轮里允许连发几条不排队。</summary>
    public int Burst { get; init; } = DefaultBurst;

    /// <summary>单条消息最多愿意排队等多久（毫秒）；超过直接拒绝。</summary>
    public int MaxQueueWaitMs { get; init; } = DefaultMaxQueueWaitMs;

    /// <summary>
    /// 归一化：负值按 0（关闭）处理，突发容量至少 1。
    /// </summary>
    /// <remarks>
    /// 配置读错（负数 / 0 条突发）不该让发送直接卡死 —— 这里的口径是「关掉那层闸门」，
    /// 而真正的边界校验在 <c>NumericSettingsSchema</c>（服务端拒绝越界写入）。
    /// </remarks>
    public SendRateOptions Normalize() => this with
    {
        GlobalIntervalMs = Math.Max(0, GlobalIntervalMs),
        MaxConsecutive = Math.Max(1, MaxConsecutive),
        CooldownMs = Math.Max(0, CooldownMs),
        PerTargetPerMinute = Math.Max(0, PerTargetPerMinute),
        PerTargetPerDay = Math.Max(0, PerTargetPerDay),
        Burst = Math.Max(1, Burst),
        MaxQueueWaitMs = Math.Max(0, MaxQueueWaitMs),
    };
}
