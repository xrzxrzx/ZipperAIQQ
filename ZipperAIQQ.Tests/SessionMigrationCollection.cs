namespace ZipperAIQQ.Tests;

/// <summary>
/// 会话迁移相关用例的 xUnit 集合。
/// </summary>
/// <remarks>
/// 迁移的串行锁是**进程级**的（一把静态 <c>SemaphoreSlim</c>，设计如此：单实例部署，
/// 同一时刻只允许一个迁移在跑）。而 xUnit 默认让不同测试类**并行**执行 ——
/// 于是"并发第二个被拒"那条用例会被另一个类的正常迁移误伤。
/// 把用到迁移的测试类放进同一个集合，它们就不再互相并行。
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SessionMigrationCollection
{
    /// <summary>集合名。</summary>
    public const string Name = "会话迁移";
}
