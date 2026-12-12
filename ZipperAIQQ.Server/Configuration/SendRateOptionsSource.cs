using Serilog;
using ZipperAIQQ.Channel.Throttling;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Configuration;

/// <summary>
/// 发送限速参数的**运行期来源**：每次发送前读一次 <c>RuntimeSettings</c>，没写过的键回落启动配置。
/// </summary>
/// <remarks>
/// <para>
/// 为什么是"每次读"而不是"启动灌一次"：B5 的四个参数要求**改完立即生效**（A-22）。
/// 启动灌一次的话，客户端「运行与行为」页改完还得重启服务 —— 那等于没有配置入口。
/// 代价是每次发送多几次 SQLite 点查；发送本身受 1.2 秒间隔约束，这点开销可以忽略。
/// </para>
/// <para>
/// 读失败**不抛**：发送不该因为配置读不出来就失败，回落到启动配置继续跑（记 Debug，不刷 Warning ——
/// 真出问题时启动日志里那份"生效值"就是实际在用的值）。
/// </para>
/// </remarks>
public sealed class SendRateOptionsSource : ISendRateOptionsSource
{
    private readonly IRuntimeSettingsStore _settings;
    private readonly SendRateOptions _bootstrap;
    private readonly ILogger _logger;

    private int _loggedOverride;

    public SendRateOptionsSource(IRuntimeSettingsStore settings, ServerOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _logger = logger;

        // 启动配置（含 YAML / 环境变量 / 启动时从库里覆盖的值）就是回退口径
        _bootstrap = new SendRateOptions
        {
            GlobalIntervalMs = options.SendIntervalMs,
            MaxConsecutive = options.MaxConsecutive,
            CooldownMs = options.CooldownMs,
            PerTargetPerMinute = options.SendPerTargetPerMinute,
            PerTargetPerDay = options.SendPerTargetPerDay,
            Burst = options.SendBurst,
        }.Normalize();
    }

    /// <inheritdoc />
    public async Task<SendRateOptions> GetAsync(CancellationToken ct = default)
    {
        var current = await ReadAsync(ct).ConfigureAwait(false);

        // 运行期值真的和启动值不一样时才说一次（否则每次发送一行日志就没法看了）
        if (current != _bootstrap && Interlocked.Exchange(ref _loggedOverride, 1) == 0)
        {
            _logger.Information(
                "发送限速已按运行期设置生效（与启动值不同）：间隔={Interval}ms 连发={Consecutive} 冷却={Cooldown}ms " +
                "每目标={PerMinute}条/分 {PerDay}条/天 突发={Burst}",
                current.GlobalIntervalMs, current.MaxConsecutive, current.CooldownMs,
                current.PerTargetPerMinute, current.PerTargetPerDay, current.Burst);
        }

        return current;
    }

    /// <summary>读当前值（失败回落启动值）。</summary>
    private async Task<SendRateOptions> ReadAsync(CancellationToken ct)
    {
        async Task<int> ReadIntAsync(string key, int fallback)
        {
            var raw = await _settings.GetAsync(key, ct).ConfigureAwait(false);
            return int.TryParse(
                raw,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : fallback;
        }

        try
        {
            var interval = await ReadIntAsync(
                NumericSettingsSchema.SendIntervalKey, _bootstrap.GlobalIntervalMs).ConfigureAwait(false);
            var consecutive = await ReadIntAsync(
                NumericSettingsSchema.SendMaxConsecutiveKey, _bootstrap.MaxConsecutive).ConfigureAwait(false);
            var cooldown = await ReadIntAsync(
                NumericSettingsSchema.SendCooldownKey, _bootstrap.CooldownMs).ConfigureAwait(false);
            var perMinute = await ReadIntAsync(
                NumericSettingsSchema.SendPerTargetPerMinuteKey, _bootstrap.PerTargetPerMinute).ConfigureAwait(false);
            var perDay = await ReadIntAsync(
                NumericSettingsSchema.SendPerTargetPerDayKey, _bootstrap.PerTargetPerDay).ConfigureAwait(false);
            var burst = await ReadIntAsync(
                NumericSettingsSchema.SendBurstKey, _bootstrap.Burst).ConfigureAwait(false);

            return new SendRateOptions
            {
                GlobalIntervalMs = interval,
                MaxConsecutive = consecutive,
                CooldownMs = cooldown,
                PerTargetPerMinute = perMinute,
                PerTargetPerDay = perDay,
                Burst = burst,
                MaxQueueWaitMs = _bootstrap.MaxQueueWaitMs,
            }.Normalize();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "读取发送限速参数失败，沿用启动配置");
            return _bootstrap;
        }
    }
}
