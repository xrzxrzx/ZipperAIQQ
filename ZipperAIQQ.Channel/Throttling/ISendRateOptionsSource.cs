using ZipperAIQQ.Core.Time;

namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 发送限速的**参数来源**：每次发送前取一次当前生效值。
/// </summary>
/// <remarks>
/// <para>
/// 为什么做成「每次发送前取」而不是「构造时灌一次」：B5 的四个参数要求
/// **改完立即生效**（A-22）。构造时灌的写法（<c>ThrottledMessageChannel</c> 以前就是这样）
/// 必须重启服务才换得动参数，等于没有配置入口。
/// </para>
/// <para>
/// 接口放在 Channel 侧、实现放在 Server 侧：Channel 不认识 <c>IRuntimeSettingsStore</c>
/// （那是 Storage 的东西），只要求「给我一份当前参数」。
/// </para>
/// </remarks>
public interface ISendRateOptionsSource
{
    /// <summary>取当前生效的限速参数。实现**不应该**抛异常（读配置失败要给回退值）。</summary>
    Task<SendRateOptions> GetAsync(CancellationToken ct = default);
}
