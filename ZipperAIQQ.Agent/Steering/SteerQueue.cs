namespace ZipperAIQQ.Agent.Steering;

/// <summary>
/// 引导队列（R-04 / K-3）：运行中到达、要注入当前轮的消息文本。
/// </summary>
/// <remarks>
/// <para>
/// 只存文本：注入点是「下一次模型调用之前」，那时消息早已落库，
/// 这里再带一堆元数据没有意义，反而容易和批次合并口径打架。
/// </para>
/// <para>
/// ⚠️ <b>为什么不能「取走即消费」</b>（BUG-06 的根因之一）：
/// <see cref="Drain"/> 发生在<em>下一次模型调用开头</em>，而那次调用的结果能不能真的
/// 变成一条<em>发出去的消息</em>，这一刻根本不知道 —— 模型可能只调了个失败的工具、
/// 可能返回空输出、可能整轮超时、也可能直接抛异常。
/// 一取走就清空，这条插话就在无声无息里消失了，用户看到的就是「插话没反应」。
/// </para>
/// <para>
/// 所以取走只是把它变成 <b>in-flight（已注入、未生效）</b>：
/// <see cref="Commit"/> 由<em>发送成功</em>来确认落地；
/// <see cref="RollbackInFlight"/> 把没落地的退回队头，交给下一轮真正回复。
/// 记账只在这里一处，上层不另存状态 —— 两份记账一定会对不上。
/// </para>
/// </remarks>
public sealed class SteerQueue
{
    private readonly Queue<string> _items = new();

    /// <summary>已被注入、但还没有任何一条消息发出去确认生效的文本。</summary>
    private readonly List<string> _inFlight = [];

    private readonly object _gate = new();

    /// <summary>待注入文本条数（**不含**已注入待确认的，那些已不在队列里）。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    /// <summary>
    /// 已注入、尚未确认生效的条数。
    /// </summary>
    /// <remarks>
    /// 纯观测用：它回答「现在有几条插话悬在半空」—— 就是 <see cref="Drain"/> 之后、
    /// <see cref="Commit"/> 或 <see cref="RollbackInFlight"/> 之前的那一小段。
    /// </remarks>
    public int InFlightCount
    {
        get
        {
            lock (_gate)
            {
                return _inFlight.Count;
            }
        }
    }

    public void Enqueue(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (_gate)
        {
            _items.Enqueue(text.Trim());
        }
    }

    /// <summary>取走全部待注入文本（没有返回空）。</summary>
    /// <remarks>
    /// 取走**不等于**生效：返回的同时把它们记进 in-flight，
    /// 等发送成功走 <see cref="Commit"/>，或轮末走 <see cref="RollbackInFlight"/> 退回。
    /// </remarks>
    public IReadOnlyList<string> Drain()
    {
        lock (_gate)
        {
            if (_items.Count == 0)
            {
                return [];
            }

            var all = _items.ToList();
            _items.Clear();

            // 注入 ≠ 生效：先记账，别让「模型看见了但一个字都没发」的插话在这里蒸发
            _inFlight.AddRange(all);
            return all;
        }
    }

    /// <summary>
    /// 确认 in-flight 里的插话**确实落了地**（模型看见它之后发过消息）。
    /// </summary>
    /// <remarks>
    /// 只在「发送成功」之后调：发送成功是唯一的生效证据。
    /// 调了就清空，重复调是空操作。
    /// </remarks>
    public void Commit()
    {
        lock (_gate)
        {
            _inFlight.Clear();
        }
    }

    /// <summary>
    /// 把 in-flight 退回队列**队头**并返回它们（供上层改走下一轮）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 幂等：退一次就清空 in-flight，重复调用返回空 —— 同一条插话<b>只能</b>退回一次，
    /// 否则下一轮会把同一句话回两遍。
    /// </para>
    /// <para>
    /// 退回位置必须在<b>队头</b>：in-flight 比队列里剩下的那些更早到达，
    /// 顺序一乱，下一轮就会把插话接在后面的新消息之后，语义直接反了。
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> RollbackInFlight()
    {
        lock (_gate)
        {
            if (_inFlight.Count == 0)
            {
                return [];
            }

            var rolledBack = _inFlight.ToList();
            _inFlight.Clear();

            // 队头：先放退回的（更早到达），再放原本就在队列里的
            var remaining = _items.ToList();
            _items.Clear();

            foreach (var text in rolledBack)
            {
                _items.Enqueue(text);
            }

            foreach (var text in remaining)
            {
                _items.Enqueue(text);
            }

            return rolledBack;
        }
    }
}
