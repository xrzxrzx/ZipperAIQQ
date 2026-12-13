namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// 给 <see cref="ZipperAIQQ.Server.Configuration.ServerConfigLoader.Load"/> 补一个 <c>qqbot</c> 秘钥。
/// </summary>
/// <remarks>
/// <para>
/// 为什么需要它：B6（NapCat 下线）之后 <c>qq.driver</c> 默认就是 <c>official</c>，
/// 而 <c>ServerOptions.ValidateRequired</c> 要求"走官方通道必须配好 AppID / AppSecret"。
/// AppSecret **只从环境变量读**（<c>ZIPPER_QQBOT_SECRET</c>，刻意的：明文不落 yaml），
/// 于是"只想验 YAML 映射"的用例也被这一条挡住 —— 给它一个临时值，验完立刻还原。
/// </para>
/// <para>
/// ⚠️ 为什么带锁：环境变量是**进程级**的，而 xunit 默认按类并行。
/// 本工程里读这个变量的只有 <see cref="ZipperAIQQ.Server.Configuration.ServerOptions.FromEnvironment"/>，
/// 调用它的测试类都走这里，所以锁一上就真的串行了。
/// 不要绕过它直接 <c>Environment.SetEnvironmentVariable</c> —— 那会让
/// 「yaml 里写 secret 也必须被忽略」那条用例偶发变红（它依赖"环境里没有 secret"）。
/// </para>
/// </remarks>
internal static class QqBotTestEnv
{
    /// <summary>锁对象：本工程里所有"临时改 <c>ZIPPER_QQBOT_SECRET</c>"的地方共用一个。</summary>
    private static readonly object Gate = new();

    /// <summary>
    /// 在 <c>using</c> 作用域内让环境里有 AppSecret；退出作用域还原成之前的值（含"之前没有"）。
    /// </summary>
    public static IDisposable WithAppSecret(string secret = "test-only-secret")
    {
        Monitor.Enter(Gate);
        var previous = Environment.GetEnvironmentVariable("ZIPPER_QQBOT_SECRET");

        try
        {
            Environment.SetEnvironmentVariable("ZIPPER_QQBOT_SECRET", secret);
        }
        catch
        {
            Monitor.Exit(Gate);
            throw;
        }

        return new Scope(previous);
    }

    /// <summary>
    /// 在 <c>using</c> 作用域内保证环境里**没有** AppSecret，退出时还原。
    /// </summary>
    /// <remarks>
    /// 为什么这个也要拿锁：断言"缺 secret 必须拒绝启动"的用例与
    /// <see cref="WithAppSecret"/> 是**同一份进程级变量**的两面 —— 不拿锁时，
    /// 另一个类正在临时塞 secret，这条用例就会莫名加载成功再变红
    /// （2026-12-12 实测偶发：单跑绿、整跑红，正是这里漏了锁）。
    /// </remarks>
    public static IDisposable WithNoAppSecret()
    {
        Monitor.Enter(Gate);
        var previous = Environment.GetEnvironmentVariable("ZIPPER_QQBOT_SECRET");

        try
        {
            Environment.SetEnvironmentVariable("ZIPPER_QQBOT_SECRET", null);
        }
        catch
        {
            Monitor.Exit(Gate);
            throw;
        }

        return new Scope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            try
            {
                Environment.SetEnvironmentVariable("ZIPPER_QQBOT_SECRET", previous);
            }
            finally
            {
                Monitor.Exit(Gate);
            }
        }
    }
}
