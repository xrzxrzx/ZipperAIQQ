using ZipperAIQQ.Channel.QqBot;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// access_token 的缓存与刷新：**提前 60 s**、按**剩余寿命**算、并发**只刷一次**。
/// </summary>
/// <remarks>
/// 三条都来自实测：<c>expires_in</c> 见过 7010 s / 1350 s（不是固定 7200），
/// 而一个回合里会同时打好几个请求，各刷一次会互相覆盖。
/// </remarks>
public sealed class QqBotAuthTests
{
    /// <summary>可拨的假时钟（不动真 sleep）。</summary>
    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan span) => _now += span;
    }

    private sealed class CountingEndpoint(TimeSpan lifetime) : IQqBotTokenEndpoint
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Task<QqBotToken> FetchAsync(CancellationToken ct)
        {
            var index = Interlocked.Increment(ref _count);
            return Task.FromResult(new QqBotToken($"token-{index}", lifetime));
        }
    }

    [Fact]
    public async Task 有效期内复用同一个token()
    {
        var endpoint = new CountingEndpoint(TimeSpan.FromSeconds(7200));
        var auth = new QqBotAuth(endpoint);

        Assert.Equal("token-1", await auth.GetTokenAsync(CancellationToken.None));
        Assert.Equal("token-1", await auth.GetTokenAsync(CancellationToken.None));
        Assert.Equal(1, endpoint.Count);
    }

    [Fact]
    public async Task 剩余寿命进入60秒前就刷新()
    {
        var time = new FakeTime(DateTimeOffset.UnixEpoch);
        var endpoint = new CountingEndpoint(TimeSpan.FromSeconds(120));
        var auth = new QqBotAuth(endpoint, TimeSpan.FromSeconds(60), time);

        Assert.Equal("token-1", await auth.GetTokenAsync(CancellationToken.None));

        // 已过 50 s：还剩 70 s > 60 s 提前量 → 继续用旧的
        time.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal("token-1", await auth.GetTokenAsync(CancellationToken.None));
        Assert.Equal(1, endpoint.Count);

        // 再走 20 s：只剩 50 s < 60 s 提前量 → 刷新
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal("token-2", await auth.GetTokenAsync(CancellationToken.None));
        Assert.Equal(2, endpoint.Count);
    }

    [Fact]
    public async Task 短寿命token不被当成满7200秒()
    {
        // 实测拿到过 expires_in=1350 的 token：固定 7200 会在 1290 s 后仍判"有效"，随后全是 401
        var time = new FakeTime(DateTimeOffset.UnixEpoch);
        var endpoint = new CountingEndpoint(TimeSpan.FromSeconds(1350));
        var auth = new QqBotAuth(endpoint, TimeSpan.FromSeconds(60), time);

        await auth.GetTokenAsync(CancellationToken.None);

        time.Advance(TimeSpan.FromSeconds(1280));
        await auth.GetTokenAsync(CancellationToken.None);
        Assert.Equal(1, endpoint.Count);

        time.Advance(TimeSpan.FromSeconds(20)); // 剩余 50 s
        await auth.GetTokenAsync(CancellationToken.None);
        Assert.Equal(2, endpoint.Count);
    }

    [Fact]
    public async Task 并发只刷一次()
    {
        var endpoint = new SlowEndpoint();
        var auth = new QqBotAuth(endpoint);

        var calls = Enumerable.Range(0, 8)
            .Select(_ => auth.GetTokenAsync(CancellationToken.None).AsTask())
            .ToArray();

        await Task.WhenAll(calls);

        Assert.Equal(1, endpoint.Count);
        Assert.All(calls, t => Assert.Equal("token-1", t.Result));
    }

    [Fact]
    public async Task 寿命缺失的token不会每个请求都重新鉴权()
    {
        // expires_in 缺失时端点给的就是 TimeSpan.Zero —— 原样存下来会让缓存判据永远不成立
        var endpoint = new CountingEndpoint(TimeSpan.Zero);
        var auth = new QqBotAuth(endpoint);

        await auth.GetTokenAsync(CancellationToken.None);
        await auth.GetTokenAsync(CancellationToken.None);
        await auth.GetTokenAsync(CancellationToken.None);

        // 兜底 7200 s：三次调用只鉴权一次（旧行为是三次都重新取，直接把 token 接口打到限流）
        Assert.Equal(1, endpoint.Count);
    }

    [Fact]
    public async Task 寿命比提前量还短时仍能用掉一半寿命()
    {
        // expires_in=60，提前量也是 60：不夹紧的话 refreshAt = 到期 - 60 = 现在 → 取到即作废
        var time = new FakeTime(DateTimeOffset.UnixEpoch);
        var endpoint = new CountingEndpoint(TimeSpan.FromSeconds(60));
        var auth = new QqBotAuth(endpoint, TimeSpan.FromSeconds(60), time);

        await auth.GetTokenAsync(CancellationToken.None);
        Assert.Equal(1, endpoint.Count);

        // 提前量夹到 60/2 = 30 s：走到第 29 s 仍然是新鲜的
        time.Advance(TimeSpan.FromSeconds(29));
        await auth.GetTokenAsync(CancellationToken.None);
        Assert.Equal(1, endpoint.Count);

        // 越过 30 s 才刷新
        time.Advance(TimeSpan.FromSeconds(2));
        await auth.GetTokenAsync(CancellationToken.None);
        Assert.Equal(2, endpoint.Count);
    }

    [Fact]
    public async Task 作废后下一次重新取()
    {
        var endpoint = new CountingEndpoint(TimeSpan.FromSeconds(7200));
        var auth = new QqBotAuth(endpoint);

        await auth.GetTokenAsync(CancellationToken.None);
        auth.Invalidate();

        Assert.Equal("token-2", await auth.GetTokenAsync(CancellationToken.None));
        Assert.Equal(2, endpoint.Count);
    }

    /// <summary>故意慢一点的 endpoint：让 8 个调用真的同时挤在锁上。</summary>
    private sealed class SlowEndpoint : IQqBotTokenEndpoint
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public async Task<QqBotToken> FetchAsync(CancellationToken ct)
        {
            var index = Interlocked.Increment(ref _count);
            await Task.Delay(50, ct);
            return new QqBotToken($"token-{index}", TimeSpan.FromSeconds(7200));
        }
    }
}
