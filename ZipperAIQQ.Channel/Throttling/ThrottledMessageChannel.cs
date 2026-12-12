using System.Collections.Concurrent;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Channel.Throttling;

/// <summary>
/// 给任意通道加「**全局**最短发送间隔 + 连发冷却 + **按目标**令牌桶与每日额度」的装饰器。
/// </summary>
/// <remarks>
/// <para>
/// **为什么在通道层**：所有出站消息都必须过这里，不存在"某条路径绕过限流"。
/// 上层（Agent/工具）不需要知道限速的存在 —— 对外契约仍是 <see cref="IMessageChannel"/>。
/// </para>
/// <para>
/// **三层闸门**（B5 / G5）：
/// ① 全局最小间隔（默认 1200ms）—— 平滑同一个 QQ 号的发信速率；
/// ② per-target 令牌桶（默认 14 条/分钟、突发 3 条）—— 官方按群/按人限速，只看全局会被单个热门群吃满；
/// ③ 连发冷却（默认 4 条后歇 15 秒）—— 防「一轮刷十几条」这种最像机器人的形态；
/// 外加每日硬额度（默认 800 条/目标，北京时间 0 点重置）。
/// </para>
/// <para>
/// **per-target 的键是 <see cref="ChatRef.SessionId"/></b>（<c>qqbot:g…</c> / <c>qqbot:p…</c> /
/// <c>qq:g…</c>）：主动推送与被动回复天然共用同一把桶 —— 同一个群只有一本账。
/// </para>
/// <para>
/// **等待一律在锁外**（B5 要点 2）：<see cref="SendRateLimiter.Reserve"/> 持锁只算"该等多久"，
/// 本类拿到时间戳之后再 <c>await</c>。旧实现是持着信号量 <c>Task.Delay</c>，
/// 1.2 秒 × 5 条会把后到的消息堵在锁上十几秒。
/// </para>
/// <para>
/// **顺序是硬约束**（B5 要点 1）：先判每日额度（用尽直接失败、不占全局时间轴），
/// 再排全局间隔，最后排本目标桶 —— 反过来一个额度用尽的群会占住全局锁，别处全卡。
/// </para>
/// <para>
/// **预约时刻递增 ≠ 真的串行**（B5 修订）：预约只决定"谁先开始等"，一旦等待结束，
/// 两条消息就能同时在 <c>_inner.SendAsync</c> 里飞 —— QQ 单条 205~512ms、发图约 1.2 秒，
/// 和全局间隔同一个量级，于是同一会话的两条会重叠，而官方 <c>msg_seq</c> 是按**调用时刻**
/// 分配的，结果就是一条 3 段的回复乱序到达。所以本类另有一把**只覆盖
/// <c>_inner.SendAsync</c>** 的 per-target 串行锁（跨目标仍并行、排队与等待仍在锁外）。
/// </para>
/// </remarks>
public sealed class ThrottledMessageChannel : IMessageChannel, IContactDirectory, ISendNoticeSink, ISendQuotaReader
{
    private readonly IMessageChannel _inner;
    private readonly SendRateLimiter _limiter;
    private readonly ISendRateOptionsSource? _optionsSource;
    private readonly SendRateOptions _fallbackOptions;
    private readonly ISendClock _clock;

    /// <summary>
    /// per-target 的发送锁：**只覆盖内层 <see cref="IMessageChannel.SendAsync"/>**。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 键与 <see cref="SendRateLimiter"/> 同口径（<see cref="ChatRef.SessionId"/>），
    /// 于是"同一个群的主动推送与被动回复"共用一把锁 —— 它们本来就是同一本账。
    /// </para>
    /// <para>
    /// ⚠️ **刻意不做清理**：条目数等于真实会话数（与 <see cref="SendRateLimiter"/> 的 512 量级同阶），
    /// 一个 <see cref="SemaphoreSlim"/> 只有几十字节；而"顺手删掉空闲条目"会造出一个并发窗口 ——
    /// 拿着旧引用的一方还没 <c>WaitAsync</c>，别人已经新建了一把新锁，串行当场失效。
    /// 宁可多留几百字节，也不要一个只在低概率下翻车的锁。
    /// </para>
    /// </remarks>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sendGates = new(StringComparer.Ordinal);

    /// <summary>
    /// 兼容构造：只给老三键（间隔 / 连发 / 冷却）。
    /// </summary>
    /// <remarks>
    /// per-target 那两层在这里**是关掉的**（0 = 不启用），所以老调用方的行为与 B5 之前完全一致
    /// —— 单测与临时装配不需要为了"多两个参数"改调用点。
    /// 走 Server 的装配请用另一个构造函数（参数来自配置，可热改）。
    /// </remarks>
    public ThrottledMessageChannel(
        IMessageChannel inner,
        int minIntervalMs,
        int maxConsecutive = SendRateOptions.DefaultMaxConsecutive,
        int cooldownMs = SendRateOptions.DefaultCooldownMs,
        ISendClock? clock = null)
        : this(inner, optionsSource: null, LegacyOptions(minIntervalMs, maxConsecutive, cooldownMs), clock)
    {
    }

    /// <summary>
    /// 生产构造：参数来自 <paramref name="optionsSource"/>（**每次发送前取一次**，所以改完立即生效）。
    /// </summary>
    /// <param name="inner">内层通道。</param>
    /// <param name="optionsSource">参数来源；为 <c>null</c> 时固定用 <paramref name="fallbackOptions"/>。</param>
    /// <param name="fallbackOptions">参数来源读不到时用的回退值。</param>
    /// <param name="clock">时间源（单测注入虚拟时钟；生产用真实时钟）。</param>
    public ThrottledMessageChannel(
        IMessageChannel inner,
        ISendRateOptionsSource? optionsSource,
        SendRateOptions fallbackOptions,
        ISendClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(fallbackOptions);

        _inner = inner;
        _optionsSource = optionsSource;
        _fallbackOptions = fallbackOptions.Normalize();
        _clock = clock ?? SystemSendClock.Instance;
        _limiter = new SendRateLimiter(_clock);
    }

    public string Platform => _inner.Platform;

    public string? SelfId => _inner.SelfId;

    /// <summary>按平台转发（复合通道下每个平台有自己的 selfId，节流只该管发送节奏）。</summary>
    public string? SelfIdFor(string platform) => _inner.SelfIdFor(platform);

    public event Action<string>? SelfIdChanged
    {
        add => _inner.SelfIdChanged += value;
        remove => _inner.SelfIdChanged -= value;
    }

    public ChannelCapabilities Capabilities => _inner.Capabilities;

    /// <inheritdoc />
    public ChannelCapabilities CapabilitiesFor(string platform) => _inner.CapabilitiesFor(platform);

    public Task StartAsync(CancellationToken ct = default) => _inner.StartAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// 纯转发：节流层不产生也不吞降级说明 —— 它只是"排队发送"，与内容是否原样还原无关。
    /// 不转发的话外层工具永远读不到（工具拿到的正是本包装，不是内层通道）。
    /// </remarks>
    public string? TakeLastDegraded(string platform, string sessionId) =>
        _inner is ISendNoticeSink sink ? sink.TakeLastDegraded(platform, sessionId) : null;

    /// <inheritdoc />
    public string? TakeLastDelivery(string platform, string sessionId) =>
        _inner is ISendNoticeSink sink ? sink.TakeLastDelivery(platform, sessionId) : null;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// 只读出口（B5 复检挂账 ①）：<see cref="SendRateLimiter"/> 就在本类手里，是唯一知道
    /// "这个目标还剩多少"的地方 —— 所以由本类实现这个窄接口，上层不必穿透装饰链。
    /// </para>
    /// <para>
    /// 参数走 <see cref="ResolveOptionsAsync"/>（与发送时同一份来源），所以客户端改完
    /// 限速参数后，读到的余量口径**立刻**是新值；读不到来源时退回回退值，不抛。
    /// </para>
    /// </remarks>
    public async Task<SendQuotaSnapshot?> GetQuotaAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var options = await ResolveOptionsAsync(ct).ConfigureAwait(false);
        return _limiter.Peek(options, sessionId);
    }

    public IAsyncEnumerable<InboundEvent> ReceiveAsync(CancellationToken ct) => _inner.ReceiveAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// 失败语义：**限速拒绝**用 <see cref="ChannelSendFailedException"/> 抛出去，原因写在
    /// <c>Message</c> 里（"该会话今日发送额度已用完…"），上层工具会原样回给模型。
    /// 不用 <see cref="ChannelUnavailableException"/> 是因为那会让健康状态机判"通道坏了"
    /// 进而熔断 —— 额度用完不是通道故障。
    /// </para>
    /// <para>
    /// 网关层**不新增"发不出去就静默丢"**的路径：拒绝就是异常，跟通道失败走同一条上报链路。
    /// </para>
    /// </remarks>
    public async Task SendAsync(OutgoingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        var options = await ResolveOptionsAsync(ct).ConfigureAwait(false);
        var reservation = _limiter.Reserve(options, message.Chat.SessionId);

        if (reservation.IsDenied)
        {
            // 池空**不排队**：等也没用，直接给可读失败（A-24），一条消息不挂十分钟
            throw new ChannelSendFailedException(message.Chat.Platform, reservation.DenyReason!);
        }

        if (reservation.Wait > TimeSpan.Zero)
        {
            // ⚠️ 这一步在**锁外**：预约时间戳已经在 Reserve 里推进过了，
            //    此刻没有任何锁被持有，别的目标/别的消息可以并行排队。
            await _clock.DelayAsync(reservation.Wait, ct).ConfigureAwait(false);
        }

        // ⚠️ 到这里"排队"结束了，但**发送还没互斥**：预约时刻只保证谁先开始，
        //    不保证同一目标的两条不重叠（见类型注释最后一段）。锁只圈住内层发送本身：
        //    等待在锁外、跨目标并行，同一目标严格串行 —— 顺序与 msg_seq 才对得上。
        var gate = _sendGates.GetOrAdd(message.Chat.SessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _inner.SendAsync(message, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>取当前参数；读失败退回上一份（发送不该因为配置读不出来就失败）。</summary>
    private async Task<SendRateOptions> ResolveOptionsAsync(CancellationToken ct)
    {
        if (_optionsSource is null)
        {
            return _fallbackOptions;
        }

        try
        {
            return await _optionsSource.GetAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 真正的值来源在 Server 侧（那里会记日志）；通道层只保证"不因此发不出去"
            return _fallbackOptions;
        }
    }

    /// <summary>老三键 → 参数（per-target 两层显式关闭，保持 B5 之前的行为）。</summary>
    private static SendRateOptions LegacyOptions(int minIntervalMs, int maxConsecutive, int cooldownMs)
    {
        if (maxConsecutive <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxConsecutive),
                "最大连发次数必须为正数 —— 0 或负数会让冷却逻辑永远不触发或立刻触发。");
        }

        return new SendRateOptions
        {
            GlobalIntervalMs = minIntervalMs,
            MaxConsecutive = maxConsecutive,
            CooldownMs = cooldownMs,
            PerTargetPerMinute = 0,
            PerTargetPerDay = 0,
        };
    }

    // ── IContactDirectory：纯粹转发给内层（节流只管发消息，和查询无关）──
    // 这样上层从 IMessageChannel 拿到的对象同时也具备查询能力，不必额外注入一个依赖。

    private IContactDirectory Directory =>
        _inner as IContactDirectory
        ?? throw new InvalidOperationException($"内层通道 {_inner.GetType().Name} 不支持平台查询。");

    /// <summary>改签名：纯转发（限速只管"发消息"，写操作不排队）。</summary>
    public Task SetSignatureAsync(string text, CancellationToken ct = default) =>
        Directory.SetSignatureAsync(text, ct);

    /// <summary>戳一戳：纯转发。</summary>
    public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
        Directory.SendPokeAsync(userId, groupId, ct);

    public Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default) =>
        Directory.GetFriendsAsync(ct);

    public Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default) =>
        Directory.GetGroupsAsync(ct);

    public Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default) =>
        Directory.GetGroupAsync(groupId, ct);

    public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
        string groupId, CancellationToken ct = default) =>
        Directory.GetGroupMembersAsync(groupId, ct);

    public Task<System.Text.Json.Nodes.JsonNode?> InvokeApiAsync(
        string action, System.Text.Json.Nodes.JsonObject? parameters, CancellationToken ct = default) =>
        Directory.InvokeApiAsync(action, parameters, ct);
}
