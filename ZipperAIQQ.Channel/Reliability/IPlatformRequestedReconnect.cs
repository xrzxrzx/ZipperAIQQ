namespace ZipperAIQQ.Channel.Reliability;

/// <summary>
/// 可选能力：通道能说明「最近一次断开是不是<em>平台主动要求</em>的重连」（例如 QQ 网关的 <c>op=7</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么单独一个接口而不是塞进 <see cref="IRecoverableChannel"/>：那是所有可恢复通道（含测试假通道）
/// 都要实现的契约，而"平台轮换"只有部分平台才有。看护层用 <c>as</c> 探测，探测不到就按普通断开处理。
/// </para>
/// <para>
/// 谁用：<see cref="ChannelRecoveryLoop"/> 在"恢复"那一刻问通道 —— 是平台要求的轮换就不发恢复告警
/// （用户不想在 QQ 里收到「✅ 通道 qqbot 已恢复（断开 1 秒）」这种噪声）；真故障照常告警。
/// </para>
/// </remarks>
public interface IPlatformRequestedReconnect
{
    /// <summary>
    /// 最近一次断开是否由平台要求重连触发。
    /// </summary>
    /// <remarks>
    /// <b>粘性</b>：连接恢复之后仍保留这次断开的结论，直到下一次断开（或连接异常）重新判定 ——
    /// 看护循环是在恢复<em>之后</em>才来问的，写成瞬时值就会错过。
    /// </remarks>
    bool LastDisconnectWasPlatformRequested { get; }
}
