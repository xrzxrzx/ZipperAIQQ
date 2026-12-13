using ZipperAIQQ.Agent.Steering;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// BUG-06：引导队列必须区分「已取走（注入进模型）」与「已生效（真的发出去了）」。
/// </summary>
/// <remarks>
/// 「drain 即消费」是线上插话消失的根因：注进模型之后模型可能一个字都没发出去，
/// 而文本已经被丢掉。这里锁住三条语义：Commit 真消费、Rollback 退回、退回只退一次。
/// </remarks>
public sealed class SteerQueueTests
{
    [Fact]
    public void Drain_then_Commit_clears_queue_and_in_flight()
    {
        var queue = new SteerQueue();
        queue.Enqueue("插一句");

        var drained = queue.Drain();
        Assert.Equal(["插一句"], drained);
        Assert.Equal(0, queue.Count);
        Assert.Equal(1, queue.InFlightCount);   // 取走 ≠ 生效：还挂着

        queue.Commit();

        Assert.Equal(0, queue.Count);
        Assert.Equal(0, queue.InFlightCount);
        Assert.Empty(queue.RollbackInFlight());   // 已生效的不许再退回（否则同一句话回两遍）
    }

    [Fact]
    public void Drain_without_commit_rolls_back_and_drain_returns_it_again_in_order()
    {
        var queue = new SteerQueue();
        queue.Enqueue("第一条");
        queue.Enqueue("第二条");

        Assert.Equal(["第一条", "第二条"], queue.Drain());

        var rolledBack = queue.RollbackInFlight();

        Assert.Equal(["第一条", "第二条"], rolledBack);
        Assert.Equal(0, queue.InFlightCount);

        // 退回后能再次被 drain 出来，且顺序不变（顺序错了插话的语义就反了）
        Assert.Equal(["第一条", "第二条"], queue.Drain());
    }

    [Fact]
    public void Rollback_puts_text_at_the_head_so_older_steer_stays_first()
    {
        var queue = new SteerQueue();
        queue.Enqueue("先插的");
        queue.Drain();          // 「先插的」进 in-flight

        queue.Enqueue("后到的");

        Assert.Equal(["先插的"], queue.RollbackInFlight());

        // 队头：已注入的更早到达，必须排在新消息前面
        Assert.Equal(["先插的", "后到的"], queue.Drain());
    }

    [Fact]
    public void Rollback_is_idempotent_and_never_returns_the_same_text_twice()
    {
        var queue = new SteerQueue();
        queue.Enqueue("只退一次");
        queue.Drain();

        Assert.Equal(["只退一次"], queue.RollbackInFlight());
        Assert.Empty(queue.RollbackInFlight());   // 幂等：第二次空
        Assert.Equal(0, queue.InFlightCount);
    }

    [Fact]
    public void Commit_without_drain_is_a_no_op()
    {
        var queue = new SteerQueue();
        queue.Enqueue("还没注入");

        queue.Commit();   // 发送成功但这一轮根本没注入过（例如注入前就发了）：不许把待注入的清掉

        Assert.Equal(1, queue.Count);
    }
}
