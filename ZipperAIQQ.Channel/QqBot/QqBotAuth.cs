namespace ZipperAIQQ.Channel.QqBot;

/// <summary>access_token 的来源（缓存 + 刷新由实现负责）。</summary>
public interface IQqBotTokenSource
{
    /// <summary>取当前 token；过期则刷新。并发调用**只刷一次**。</summary>
    ValueTask<string> GetTokenAsync(CancellationToken ct);

    /// <summary>
    /// 作废当前 token（收到 401 时调）。
    /// </summary>
    /// <remarks>
    /// 不作废的话，"token 被平台提前吊销"这种情况会一直拿旧 token 撞 401 直到自然过期。
    /// </remarks>
    void Invalidate();
}

/// <summary>
/// access_token 缓存：提前 60 s 刷新 + **单飞**（并发只刷一次）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么必须单飞：一个回合里会同时打「发消息 / 上传图片 / 查群信息」好几个请求，
/// 若各自发现 token 过期就各刷一次 —— 既浪费配额，又会让先刷出来的 token 立刻被后一个覆盖。
/// </para>
/// <para>
/// 刷新判据用的是**剩余寿命**（见 <see cref="QqBotToken.ExpiresIn"/>），
/// 且提前量从"本次拿到的寿命"里扣 —— 实测见过 1350 s 的 token，固定 7200 会算错。
/// </para>
/// </remarks>
public sealed class QqBotAuth : IQqBotTokenSource
{
    private readonly IQqBotTokenEndpoint _endpoint;
    private readonly TimeProvider _time;
    private readonly TimeSpan _refreshLead;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();

    private string? _token;
    private DateTimeOffset _expiresAt;

    /// <param name="endpoint">真正取 token 的那一跳。</param>
    /// <param name="refreshLead">提前多少秒刷新（默认 60 s）。</param>
    /// <param name="timeProvider">时钟（单测注入假时钟，避免 sleep）。</param>
    public QqBotAuth(
        IQqBotTokenEndpoint endpoint,
        TimeSpan? refreshLead = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        _endpoint = endpoint;
        _refreshLead = refreshLead ?? TimeSpan.FromSeconds(60);
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<string> GetTokenAsync(CancellationToken ct)
    {
        if (TryReadFresh() is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 双检：等锁期间可能已经被别人刷好了
            if (TryReadFresh() is { } refreshed)
            {
                return refreshed;
            }

            var token = await _endpoint.FetchAsync(ct).ConfigureAwait(false);
            Store(token);
            return token.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        lock (_sync)
        {
            _token = null;
            _expiresAt = default;
        }
    }

    private string? TryReadFresh()
    {
        lock (_sync)
        {
            if (_token is null)
            {
                return null;
            }

            return _time.GetUtcNow() < _expiresAt - _refreshLead ? _token : null;
        }
    }

    private void Store(QqBotToken token)
    {
        lock (_sync)
        {
            _token = token.AccessToken;
            _expiresAt = _time.GetUtcNow() + token.ExpiresIn;
        }
    }
}
