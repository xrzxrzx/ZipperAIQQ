namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 发送配额的**只读出口**：给定目标，读出「本分钟 / 今日还剩多少、下一条什么时候能发」。
/// </summary>
/// <remarks>
/// <para>
/// 为什么要有这个窄接口，而不是让上层直接摸 <see cref="SendRateLimiter"/>：
/// </para>
/// <list type="number">
///   <item>
///     <b>limiter 藏在装饰器里</b>：真正持有它的是 <see cref="ThrottledMessageChannel"/>，
///     外层还包着健康统计与复合通道。上层（HTTP action）拿到的是 <c>IMessageChannel</c>，
///     不该为了读一个数字去穿透三层、知道内部结构。
///   </item>
///   <item>
///     <b>只读要能证明</b>：接口只有读、没有写 —— 观测入口不提供"顺手改一下额度"的可能，
///     也不会有"读一次就把额度吃掉"这种事故（<see cref="SendRateLimiter.Peek"/> 不记账）。
///   </item>
///   <item>
///     <b>测试可替</b>：状态接口在单测里塞一个假实现即可，不必真起一条通道。
///   </item>
/// </list>
/// </remarks>
public interface ISendQuotaReader
{
    /// <summary>
    /// 读某目标的配额快照。
    /// </summary>
    /// <param name="sessionId">目标键（<see cref="Models.ChatRef.SessionId"/>，如 <c>qqbot:g…</c>）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>
    /// 快照；<c>null</c> = 这一层读不到（当前装配里没有节流层）。实现**不抛异常**：
    /// 读参数失败会退回回退值 —— 观测不该把状态接口一起拖挂。
    /// </returns>
    Task<SendQuotaSnapshot?> GetQuotaAsync(string sessionId, CancellationToken ct = default);
}
