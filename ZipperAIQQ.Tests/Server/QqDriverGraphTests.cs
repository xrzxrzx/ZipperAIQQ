using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Server.Composition;
using ZipperAIQQ.Server.Configuration;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// 服务图在**两种 QQ 驱动**下都必须可构建（B6 预备）。
/// </summary>
/// <remarks>
/// <para>
/// 背景：QQ 的两条实现（NapCat / 官方平台）是**互斥**的 —— <c>qq.driver</c> 决定谁进复合通道、
/// 谁被看门狗盯。这类"按开关决定注册"的分支最容易出的错是**只在一条分支上验证过**：
/// 默认值那条（napcat）天天跑，official 那条要等到真正切换那天才第一次被解析，
/// 那时才发现某个依赖没注册，就是"部署启动才炸"。
/// </para>
/// <para>
/// 与 <see cref="ServiceGraphTests"/> 的分工：那个用默认驱动守住"服务图不缺依赖"，
/// 这个专门盯 official 分支 —— 两条分支各构建一次。
/// </para>
/// </remarks>
public sealed class QqDriverGraphTests
{
    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication()
        {
        }
    }

    private static ServiceProvider Build(string driver)
    {
        var services = new ServiceCollection();
        services.AddSerilog(new LoggerConfiguration().CreateLogger(), dispose: false);
        services.AddDataProtection();
        services.AddSingleton<IHostApplicationLifetime>(new FakeLifetime());

        services.AddZipperServices(
            new ServerOptions
            {
                NapCatWebSocketUrl = "ws://127.0.0.1:1",
                LlmApiKey = "test",
                LlmBaseUrl = "https://api.example",
                LlmModel = "deepseek-chat",
                HttpAddress = "127.0.0.1:5180",
                QqDriver = driver,
                QqBot = new ZipperAIQQ.Channel.QqBot.QqBotOptions
                {
                    AppId = "1000000001",
                    AppSecret = "test-secret",
                },
            },
            "Data Source=:memory:");

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });
    }

    [Theory]
    [InlineData("napcat")]
    [InlineData("official")]
    public async Task Service_graph_builds_for_both_qq_drivers(string driver)
    {
        await using var provider = Build(driver);
        Assert.NotNull(provider.GetRequiredService<IMessageChannel>());
    }

    [Theory]
    [InlineData("napcat")]
    [InlineData("official")]
    public async Task Lookup_of_active_recoverable_channel_does_not_throw(string driver)
    {
        // 看门狗只盯"当前生效的那条"：这条能解析出来，说明两台分支的注册都齐。
        await using var provider = Build(driver);
        Assert.NotNull(provider.GetRequiredService<ZipperAIQQ.Channel.Reliability.IRecoverableChannel>());
    }

    [Theory]
    [InlineData("napcat", "qq")]
    [InlineData("official", "qqbot")]
    public async Task Active_qq_channel_is_registered_as_recoverable_exactly_once(string driver, string platform)
    {
        // P1-4（B6 预备提交引入的 bug）：official 分支里同一次注册出现了两遍 ——
        // 一处是按驱动二选一，另一处在官方通道块内。而 ChannelSupervisor 收的是
        // IEnumerable<IRecoverableChannel>，于是官方驱动下起**两条恢复循环盯同一个实例**：
        // 日志每轮打两遍，TryRecoverAsync 还会并发（一边刚 StartAsync，另一边又判成该重连）。
        await using var provider = Build(driver);

        var qqChannels = provider
            .GetServices<ZipperAIQQ.Channel.Reliability.IRecoverableChannel>()
            .Where(c => string.Equals(c.Platform, "qq", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(c.Platform, "qqbot", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // 抖音那条不在这个口径里（另一个平台，常驻注册）
        var only = Assert.Single(qqChannels);
        Assert.Equal(platform, only.Platform, ignoreCase: true);
    }

    [Theory]
    [InlineData("napcat", true)]
    [InlineData("official", false)]
    public async Task Qq_directory_is_only_mounted_for_the_active_driver(string driver, bool hasQqDirectory)
    {
        // P1-5：目录表是"这个平台接没接"的唯一事实来源。official 驱动下 NapCat 根本不连，
        // 若仍把 qq 挂进目录表，OwnerScopeResolver 会每轮对它扫群 → 必抛
        // ChannelUnavailableException → 60 秒一条 Warning，且"主人放行范围已更新"
        // 那条 10 分钟节奏的日志再也轮不到（失败即停在 60 秒重试分支）。
        await using var provider = Build(driver);

        var registry = provider.GetRequiredService<ZipperAIQQ.Server.Contacts.IContactDirectoryRegistry>();

        Assert.Equal(hasQqDirectory, registry.For("qq") is not null);

        // qqbot 只在官方驱动下接入（napcat 驱动下它连一条连接都不建立）
        Assert.Equal(driver == "official", registry.For("qqbot") is not null);

        // 抖音无条件常驻（运行期由快照决定收不收发不发）
        Assert.NotNull(registry.For("douyin"));
    }

    [Theory]
    [InlineData("napcat")]
    [InlineData("official")]
    public async Task Send_quota_reader_reaches_the_throttled_layer(string driver)
    {
        // 复检挂账 ①：getQqBotStatus 的配额余量必须来自**真正那本账**（节流层里的 limiter）。
        // 这条用例证明 DI 把窄接口接到了 IMessageChannel 的最外层装饰器上 ——
        // 若哪天退回 NullSendQuotaReader，状态页会永远显示"未知"，而这里会立刻红。
        await using var provider = Build(driver);

        var reader = provider.GetRequiredService<ZipperAIQQ.Channel.Throttling.ISendQuotaReader>();
        var quota = await reader.GetQuotaAsync("qqbot:pTEST");

        Assert.NotNull(quota);
        Assert.Equal(800, quota!.PerTargetPerDay);
        Assert.Equal(3, quota.Burst);
        Assert.Equal(3, quota.BurstAvailable);   // 全新会话：突发额度满格
    }
}
