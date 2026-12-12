namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// 一次取到的 access_token。
/// </summary>
/// <param name="AccessToken">token 本体（**不打印**）。</param>
/// <param name="ExpiresIn">
/// 该 token 的**剩余寿命**（不是固定的 7200 秒）。
/// </param>
/// <remarks>
/// 官方返回的 <c>expires_in</c> 实测出现过 7010 s 与 1350 s 两种 —— 若按 7200 硬算过期时间，
/// 第二次取到 1350 s 的 token 会提前 1.5 小时被判为"还有效"，随后所有请求 401。
/// </remarks>
public sealed record QqBotToken(string AccessToken, TimeSpan ExpiresIn)
{
    /// <summary>
    /// <c>expires_in</c> 缺失 / 非法时的兜底寿命（官方文档口径 7200 s）。
    /// </summary>
    /// <remarks>
    /// 兜底是"退一步照文档来"，不是"编一个数"：缺失就按 0 处理会让缓存层算成
    /// <c>TimeSpan.Zero</c> → 每个 API 请求都重新鉴权一次（直接把 token 接口打出限流）。
    /// </remarks>
    public const int DefaultLifetimeSeconds = 7200;

    /// <summary>缺失 / 非正数的寿命按 <see cref="DefaultLifetimeSeconds"/> 兜底，其余原样返回。</summary>
    public static TimeSpan NormalizeLifetime(TimeSpan lifetime) =>
        lifetime > TimeSpan.Zero ? lifetime : TimeSpan.FromSeconds(DefaultLifetimeSeconds);
}

/// <summary>
/// 取 token 的最底层动作（HTTP 那一跳）。
/// </summary>
/// <remarks>
/// 抽成接口的唯一目的：单测要能验「剩余寿命 + 提前 60 s 刷新 + 单飞」而**不发真实网络请求**。
/// </remarks>
public interface IQqBotTokenEndpoint
{
    /// <summary>取一个新的 access_token。</summary>
    Task<QqBotToken> FetchAsync(CancellationToken ct);
}
