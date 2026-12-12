namespace ZipperAIQQ.Server.Config;

/// <summary>
/// 一条可配置的**数值型**运行参数（M2-E 补：这些以前只能改环境变量重启）。
/// </summary>
/// <param name="Key">存储键（RuntimeSettings 表的主键）。</param>
/// <param name="Label">给界面看的中文名。</param>
/// <param name="Min">允许的最小值（含）。</param>
/// <param name="Max">允许的最大值（含）。</param>
/// <param name="Default">未配置时的默认值。</param>
/// <param name="Unit">单位（仅显示用）。</param>
public sealed record NumericSetting(
    string Key,
    string Label,
    double Min,
    double Max,
    double Default,
    string Unit);

/// <summary>
/// 数值参数的**唯一白名单 + 取值范围**。
/// </summary>
/// <remarks>
/// <para>
/// 校验放在服务端、不在 UI：UI 的 NumberBox 只是引导，
/// **真正的边界必须在服务端**（否则一个手写 HTTP 请求就能把冷却时间设成负数）。
/// </para>
/// <para>
/// 键名用 <c>组.参数</c> 的形式，和 <c>replymode:*</c> / <c>notice.reply:*</c> 一起放在 RuntimeSettings 表里。
/// </para>
/// </remarks>
public static class NumericSettingsSchema
{
    public const string SendIntervalKey = "send.intervalMs";
    public const string SendMaxConsecutiveKey = "send.maxConsecutive";
    public const string SendCooldownKey = "send.cooldownMs";

    // ── B5：per-target 令牌桶 / 每日额度 / 突发容量（G5 拍板值）──

    /// <summary>单个目标每分钟最多几条。</summary>
    public const string SendPerTargetPerMinuteKey = "send.perTargetPerMinute";

    /// <summary>单个目标每天最多几条（北京时间 0 点重置）。</summary>
    public const string SendPerTargetPerDayKey = "send.perTargetPerDay";

    /// <summary>一轮里允许连发几条不排队。</summary>
    public const string SendBurstKey = "send.burst";

    // ── B5：条数预算（原先写死在代码里，现在可配且改完立即生效）──

    /// <summary>Short 场景字数。</summary>
    public const string ReplyShortCharsKey = "reply.lengthShortChars";

    /// <summary>Short 场景条数。</summary>
    public const string ReplyShortMessagesKey = "reply.lengthShortMessages";

    /// <summary>Normal 场景字数。</summary>
    public const string ReplyNormalCharsKey = "reply.lengthNormalChars";

    /// <summary>Normal 场景条数。</summary>
    public const string ReplyNormalMessagesKey = "reply.lengthNormalMessages";

    /// <summary>Long 场景字数。</summary>
    public const string ReplyLongCharsKey = "reply.lengthLongChars";

    /// <summary>Long 场景条数。</summary>
    public const string ReplyLongMessagesKey = "reply.lengthLongMessages";

    public const string FileMaxBytesKey = "file.maxBytes";
    public const string HotWindowKey = "context.hotWindow";

    /// <summary>
    /// JEV 判断灵敏度（decisions 模型的概率阈值）。
    /// </summary>
    /// <remarks>
    /// 调低 → 更爱插话（漏回代价高时用）；调高 → 更少出声（误回代价高时用）。
    /// 只在 judge 端点用 decisions 模型时生效。
    /// </remarks>
    public const string JudgeThresholdKey = "jev.threshold";

    public static readonly IReadOnlyList<NumericSetting> All =
    [
        new(SendIntervalKey, "发送间隔", 0, 10_000, 1_200, "ms"),
        new(SendMaxConsecutiveKey, "连发上限", 1, 100, 4, "条"),
        new(SendCooldownKey, "连发冷却", 0, 600_000, 15_000, "ms"),
        new(SendPerTargetPerMinuteKey, "每会话每分钟上限", 0, 600, 14, "条/分"),
        new(SendPerTargetPerDayKey, "每会话每日上限", 0, 100_000, 800, "条/天"),
        new(SendBurstKey, "突发容量", 1, 100, 3, "条"),
        new(ReplyShortCharsKey, "短回复字数", 20, 2_000, 120, "字"),
        new(ReplyShortMessagesKey, "短回复条数", 1, 20, 1, "条"),
        new(ReplyNormalCharsKey, "常规回复字数", 20, 4_000, 600, "字"),
        new(ReplyNormalMessagesKey, "常规回复条数", 1, 20, 3, "条"),
        new(ReplyLongCharsKey, "长回复字数", 20, 8_000, 1_500, "字"),
        new(ReplyLongMessagesKey, "长回复条数", 1, 20, 5, "条"),
        new(FileMaxBytesKey, "单文件读写上限", 1024, 10 * 1024 * 1024, 256 * 1024, "字节"),
        new(HotWindowKey, "上下文热窗", 4, 100, 20, "条"),
        new(JudgeThresholdKey, "JEV 判断灵敏度", 0.05, 0.95, 0.55, ""),
    ];

    public static NumericSetting? Find(string key) =>
        All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.Ordinal));

    /// <summary>按 schema 校验一个值；越界返回中文原因。</summary>
    public static bool TryValidate(string key, double value, out string? error)
    {
        var setting = Find(key);
        if (setting is null)
        {
            error = $"未知参数：{key}";
            return false;
        }

        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            error = $"{setting.Label} 必须是有限数值";
            return false;
        }

        if (value < setting.Min || value > setting.Max)
        {
            error = $"{setting.Label} 必须在 {setting.Min} ~ {setting.Max} {setting.Unit} 之间（收到 {value}）";
            return false;
        }

        error = null;
        return true;
    }
}
