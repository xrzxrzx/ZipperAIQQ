namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 「这次装配里没有节流层」时的空实现：**永远读不到快照**（返回 <c>null</c>）。
/// </summary>
/// <remarks>
/// 为什么要有它：<see cref="ISendQuotaReader"/> 的消费方（状态接口）不该被
/// "本次部署没包 <see cref="ThrottledMessageChannel"/>" 这种情况拖成空引用 ——
/// 单测、临时装配、以及未来的"直连通道"场景都会走到这里。
/// 返回 <c>null</c> 而不是"伪造一份满额快照"，是因为**读不到与额度满**是两件事：
/// 前者应该让界面显示"未知"，后者会让运维以为一切正常。
/// </remarks>
public sealed class NullSendQuotaReader : ISendQuotaReader
{
    /// <summary>无状态，可直接共享。</summary>
    public static NullSendQuotaReader Instance { get; } = new();

    private NullSendQuotaReader()
    {
    }

    /// <inheritdoc />
    public Task<SendQuotaSnapshot?> GetQuotaAsync(string sessionId, CancellationToken ct = default) =>
        Task.FromResult<SendQuotaSnapshot?>(null);
}
