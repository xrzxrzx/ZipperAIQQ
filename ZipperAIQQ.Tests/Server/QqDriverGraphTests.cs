using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using ZipperAIQQ.Server.Composition;
using ZipperAIQQ.Server.Configuration;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// 服务图在 B6（NapCat 下线）之后的样子：QQ 只剩官方通道一条。
/// </summary>
/// <remarks>
/// <para>
/// 这个文件原来是「两种驱动各构建一次图」（napcat / official 两条分支）。B6 之后
/// <c>qq.driver=napcat</c> 会在启动校验里直接失败，图里也不再有任何"按驱动二选一"的分支 ——
/// 于是那组用例的**前提消失了**，改成钉住"只剩一条"这个新事实：
/// ① 图可构建；② <c>IRecoverableChannel</c> 里 QQ 那一条**恰好一个**、且是 qqbot（P1-4 回归）；
/// ③ 目录表里没有 <c>qq</c>、有 <c>qqbot</c> 与 <c>douyin</c>（P1-5 回归）；
/// ④ 配额余量的只读出口仍然接到真正那本账上。
/// </para>
/// <para>
/// 与 <see cref="ServiceGraphTests"/> 的分工：那个守"图不缺依赖"（用默认配置），
/// 这个守"B6 之后 QQ 只有一条通道"的结构性事实。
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

    private static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSerilog(new LoggerConfiguration().CreateLogger(), dispose: false);
        services.AddDataProtection();
        services.AddSingleton<IHostApplicationLifetime>(new FakeLifetime());

        services.AddZipperServices(
            new ServerOptions
            {
                // legacy 字段仍必填（旧 yaml 里有），但 B6 之后不再有人消费它
                NapCatWebSocketUrl = "ws://127.0.0.1:1",
                LlmApiKey = "test",
                LlmBaseUrl = "https://api.example",
                LlmModel = "deepseek-chat",
                HttpAddress = "127.0.0.1:5180",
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

    [Fact]
    public async Task Service_graph_builds_after_napcat_retirement()
    {
        await using var provider = Build();
        Assert.NotNull(provider.GetRequiredService<ZipperAIQQ.Channel.IMessageChannel>());
    }

    [Fact]
    public async Task Active_qq_channel_is_registered_as_recoverable_exactly_once()
    {
        // P1-4（B6 预备提交引入的 bug）：同一个实例被注册两次 →
        // ChannelSupervisor 起**两条恢复循环盯同一个对象**（日志每轮打两遍、TryRecoverAsync 并发）。
        await using var provider = Build();

        var qqChannels = provider
            .GetServices<ZipperAIQQ.Channel.Reliability.IRecoverableChannel>()
            .Where(c => string.Equals(c.Platform, "qq", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(c.Platform, "qqbot", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var only = Assert.Single(qqChannels);
        Assert.Equal("qqbot", only.Platform, ignoreCase: true);
    }

    [Fact]
    public async Task Contact_directory_holds_qqbot_and_douyin_but_not_retired_qq()
    {
        // P1-5：目录表是"这个平台接没接"的唯一事实来源。B6 之后 QQ 只接 qqbot；
        // 若还把 qq 挂进去，OwnerScopeResolver 会每轮对它扫群 → 必抛 ChannelUnavailable →
        // 60 秒一条 Warning，且"主人放行范围已更新"那条 10 分钟节奏的日志再也轮不到。
        await using var provider = Build();

        var registry = provider.GetRequiredService<ZipperAIQQ.Server.Contacts.IContactDirectoryRegistry>();

        Assert.Null(registry.For("qq"));
        Assert.NotNull(registry.For("qqbot"));

        // 抖音无条件常驻（运行期由快照决定收不收发不发）
        Assert.NotNull(registry.For("douyin"));
    }

    [Fact]
    public async Task Send_quota_reader_reaches_the_throttled_layer()
    {
        // 复检挂账 ①：getQqBotStatus 的配额余量必须来自**真正那本账**（节流层里的 limiter）。
        // 这条用例证明 DI 把窄接口接到了 IMessageChannel 的最外层装饰器上 ——
        // 若哪天退回 NullSendQuotaReader，状态页会永远显示"未知"，而这里会立刻红。
        await using var provider = Build();

        var reader = provider.GetRequiredService<ZipperAIQQ.Channel.Throttling.ISendQuotaReader>();
        var quota = await reader.GetQuotaAsync("qqbot:pTEST");

        Assert.NotNull(quota);
        Assert.Equal(800, quota!.PerTargetPerDay);
        Assert.Equal(3, quota.Burst);
        Assert.Equal(3, quota.BurstAvailable);   // 全新会话：突发额度满格
    }
}
