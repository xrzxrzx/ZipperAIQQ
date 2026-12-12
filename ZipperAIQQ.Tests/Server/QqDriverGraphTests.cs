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
}
