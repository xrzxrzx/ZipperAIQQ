using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using ZipperAIQQ.Agent.Events;
using ZipperAIQQ.Agent.Gallery;
using ZipperAIQQ.Agent.Llm;
using ZipperAIQQ.Core.Events;
using ZipperAIQQ.Server.Api;
using ZipperAIQQ.Server.Ai;
using ZipperAIQQ.Server.External;
using ZipperAIQQ.Server.Search;
using ZipperAIQQ.Server.Composition;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Metrics;

// 中文日志在 GBK 代码页的控制台里会乱码（文件日志是 UTF-8，不受影响）
try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }

var builder = WebApplication.CreateBuilder(args);

// 日志统一交给 Serilog：关掉 ASP.NET Core 默认的 Console 提供程序，避免双份日志
builder.Logging.ClearProviders();
builder.AddZipperLogging();

ServerOptions options;
try
{
    // 只解析一次：缺配置就在这里一次性说清，不带半个配置继续跑。
    // QQ 官方平台凭据**推迟到建库之后**再判（deferQqBotCredentials）：它还能由客户端配、加密落库，
    // 而"库里到底有没有"要等 DatabaseInitializer 跑完才知道（见下方回读）。
    options = ServerConfigLoader.Load(logger: Log.Logger, deferQqBotCredentials: true);
}
catch (InvalidOperationException ex)
{
    Log.Fatal("启动失败：{Message}", ex.Message);
    await Log.CloseAndFlushAsync();
    return 1;
}

builder.AddZipperTelemetry(options);

try
{
    return await RunAsync(builder, options);
}
catch (Exception ex)
{
    Log.Fatal(ex, "启动失败");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

static async Task<int> RunAsync(WebApplicationBuilder builder, ServerOptions options)
{
    // 建库必须在 DI 之前完成：仓储假定表已存在
    var databasePath = Path.GetFullPath(options.DatabasePath);
    var directory = Path.GetDirectoryName(databasePath);
    if (!string.IsNullOrEmpty(directory))
    {
        Directory.CreateDirectory(directory);
    }

    var connectionString = $"Data Source={databasePath}";
    await new DatabaseInitializer(connectionString, Log.Logger).InitializeAsync();

    // M2-E：库里的数值参数覆盖引导配置（发送限速 / 热窗 / 文件上限），改完重启生效
    options = await RuntimeSettingsOverrides.ApplyAsync(options, connectionString, Log.Logger);

    // 2026-12-13：QQ 官方平台凭据（客户端「状态」页可配）回读到引导配置。
    // 优先级：**库 > 环境变量 > YAML** —— 库里的值是用户当场在界面上改的，它压过部署时写的值
    // 才谈得上"界面能配"。**必须早于 AddZipperServices**：QqBotChannel 拿的是这里这份快照。
    options = await QqBotCredentials.ApplyStoredAsync(options, connectionString, Log.Logger);

    // 回读之后的**完整**校验：库 / 环境变量 / YAML 三处都没有凭据时照样拒绝启动
    // （加载器那一次把凭据这一项跳过了，不能就这么带着半套配置往下跑）。
    options.ValidateRequired();

    builder.Services.AddZipperServices(options, connectionString);

    // M2-B：Data Protection —— 主密钥（密钥环）只走引导层，不入库（FR-8.8）
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(Path.GetFullPath(options.DataProtectionKeysPath)))
        .SetApplicationName("ZipperAIQQ");

    // M2-A：Kestrel 监听主地址 + 外部 WS 的反向监听块（host:port）
    var listenUrls = new List<string> { $"http://{options.HttpAddress}" };
    foreach (var server in options.ExternalReverseServers)
    {
        if (!server.Enabled)
        {
            continue;
        }

        if (System.Net.IPAddress.TryParse(server.Host, out _) ||
            string.Equals(server.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            listenUrls.Add($"http://{server.Host}:{server.Port}");
        }
        else
        {
            Log.Warning("反向监听主机无法解析，已跳过：{Host}:{Port}", server.Host, server.Port);
        }
    }

    builder.WebHost.UseUrls(listenUrls.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

    var app = builder.Build();

    // 第 17 项 / S3-C：把库里记的主人 / 管理员 / 名单**按平台**灌进运行时
    // 不灌的后果：重启后主人身份丢失、管理员名单回退到环境变量、名单回到"全放行"（曾经就是这样）
    try
    {
        var settingsStore = app.Services.GetRequiredService<ZipperAIQQ.Storage.Settings.IRuntimeSettingsStore>();
        var resolver = app.Services.GetRequiredService<ZipperAIQQ.Agent.Security.IRoleResolver>()
            as ZipperAIQQ.Agent.Security.ConfiguredRoleResolver;
        var filter = app.Services.GetRequiredService<ZipperAIQQ.Channel.Filtering.IChatFilter>();
        var directories = app.Services.GetRequiredService<ZipperAIQQ.Server.Contacts.IContactDirectoryRegistry>();

        foreach (var platform in directories.Platforms)
        {
            var (ownerFound, ownerId, _) = await ZipperAIQQ.Server.Access.AccessSettings
                .TryGetOwnerAsync(settingsStore, platform, CancellationToken.None);
            if (ownerFound && resolver is not null)
            {
                // 显式清空也要应用（ownerId 为 null = 清掉运行时的主人）
                resolver.SetOwner(platform, ownerId);
                Log.Logger.Information(
                    "{Platform} 主人已加载：{Owner}",
                    platform,
                    string.IsNullOrWhiteSpace(ownerId) ? "(已清空)" : ownerId);
            }

            var (adminsFound, admins) = await ZipperAIQQ.Server.Access.AccessSettings
                .TryGetAdminsAsync(settingsStore, platform, CancellationToken.None);
            if (adminsFound && resolver is not null)
            {
                // 空列表也是有效状态：用户清空管理员后，重启不能把旧名单带回来
                resolver.SetAdmins(platform, admins);
                Log.Logger.Information("{Platform} 管理员已加载：{Count} 人", platform, admins.Count);
            }

            // H-1：显式模式优先；没有 mode 键时回退为「并集 + 反推」（只读推导，不写库）
            var (modeFound, listMode, entries) = await ZipperAIQQ.Server.Access.AccessSettings
                .TryGetModeAsync(settingsStore, platform, CancellationToken.None);
            if (modeFound)
            {
                filter.Update(platform, new ZipperAIQQ.Channel.Filtering.ChatFilterOptions
                {
                    Mode = listMode,
                    Entries = entries,
                    AlwaysAllow = filter.AlwaysAllow(platform).ToList(),
                });
                Log.Logger.Information(
                    "{Platform} 名单已加载：{Mode} 模式，{Count} 条",
                    platform, listMode, entries.Count);

                // 白名单严格模式下的自锁提醒（2026-11-07）：主人私聊不在名单里会收不到自己的消息
                if (listMode == ZipperAIQQ.Channel.Filtering.ChatListMode.Whitelist)
                {
                    var ownerForWhitelist = await ZipperAIQQ.Server.Access.AccessSettings
                        .GetOwnerAsync(settingsStore, platform, CancellationToken.None);
                    var ownerSession = string.IsNullOrWhiteSpace(ownerForWhitelist)
                        ? null
                        : $"{platform}:p{ownerForWhitelist}";
                    if (ownerSession is not null &&
                        !entries.Any(e => ZipperAIQQ.Channel.Filtering.ChatFilter.IsMatch(e, ownerSession)))
                    {
                        Log.Logger.Warning(
                            "{Platform} 白名单里没有主人私聊 {Session} —— 严格模式下你将收不到自己的私聊，请把它加进名单",
                            platform, ownerSession);
                    }
                }
            }
        }

        // D4-a：统一身份表优先于按平台键 —— 有身份记录就以它为准（旧安装表为空则继续用 settings）
        var ownerAccounts = app.Services.GetRequiredService<ZipperAIQQ.Storage.Owners.IOwnerAccountStore>();
        var resolverForOwners = app.Services.GetRequiredService<ZipperAIQQ.Agent.Security.IRoleResolver>();
        if (resolverForOwners is ZipperAIQQ.Agent.Security.ConfiguredRoleResolver configuredOwners)
        {
            foreach (var account in await ownerAccounts.ListAsync(CancellationToken.None).ConfigureAwait(false))
            {
                configuredOwners.SetOwner(account.Platform, account.UserId);
            }
        }

        // 机器人自身账号：把库里按平台存的值灌进注册表 —— 平台握手前也能判 @
        var selfIds = app.Services.GetRequiredService<ZipperAIQQ.Server.Identity.ISelfIdRegistry>();
        foreach (var platform in directories.Platforms)
        {
            var stored = await settingsStore
                .GetAsync(
                    ZipperAIQQ.Server.Identity.SelfIdRecorder.PlatformStorageKey(platform),
                    CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(stored))
            {
                selfIds.Set(platform, stored.Trim());
                Log.Logger.Information("{Platform} 机器人自身账号已回灌：{SelfId}", platform, stored);
            }
        }
    }
    catch (Exception ex)
    {
        Log.Logger.Warning(ex, "加载主人 / 管理员 / 名单失败（不影响启动）");
    }

    // 强制解析鉴权策略：非 loopback 又没 token → 这里直接抛，拒绝启动（不裸奔）
    _ = app.Services.GetRequiredService<HttpAccessPolicy>();

    // M2-B：首次启动把环境变量种子写进运行配置；之后只认库
    var runtimeConfig = app.Services.GetRequiredService<RuntimeConfigService>();
    await runtimeConfig.SeedFromEnvironmentAsync(options);

    // 密钥收敛（问题记录 06 §5）：先把 legacy 端点密文提升进全局槽位，下游（对话 / 搜索）才有 key 可读。
    // 顺序不能挪到 ReloadAsync 之后 —— 否则首轮会用「一把 key 都没有」的状态建客户端。
    await app.Services.GetRequiredService<IDeepSeekKeyProvider>().InitializeAsync();

    // 对话增强开关（T2.6）：必须在 ReloadAsync 之前读回，否则首轮客户端拿到的是"全关"快照。
    await app.Services.GetRequiredService<ZipperAIQQ.Server.Ai.DialogEnhanceService>().InitializeAsync();

    // 表达档位（B6）：Agent 每轮读它的快照；不读回就一直是默认的「日常」档
    await app.Services.GetRequiredService<ZipperAIQQ.Server.Express.ExpressOptionsService>().InitializeAsync();

    // 外部 WS 配置（客户端可改）先读回 RuntimeSettings
    await app.Services.GetRequiredService<ExternalOptionsService>().InitializeAsync();

    // 网页搜索配置（与模型独立）先读回库
    await app.Services.GetRequiredService<SearchOptionsService>().InitializeAsync();

    // 邮件接入的运行时开关（S3-F 补）：先读回库，管道随后按它决定起点 / 停源
    await app.Services.GetRequiredService<ZipperAIQQ.Server.Mail.MailOptionsService>().InitializeAsync();

    // 抖音 sidecar 配置（S3-F / 决策七）：先读回库，再把变更推给通道
    var douyinOptions = app.Services.GetRequiredService<ZipperAIQQ.Server.Channels.DouyinOptionsService>();
    var douyinChannel = app.Services.GetRequiredService<ZipperAIQQ.Server.Channels.DouyinChannel>();
    await douyinOptions.InitializeAsync();
    douyinChannel.UpdateOptions(douyinOptions.Current.ToOptions());
    douyinOptions.Changed += () => douyinChannel.UpdateOptions(douyinOptions.Current.ToOptions());

    // 按运行配置建（或重建）LLM 客户端；配置写错只会保留旧客户端，不会起不来
    await app.Services.GetRequiredService<IChatClientProvider>().ReloadAsync();

    ApiEndpoint.Map(app);
    EventEndpoint.Map(app);
    ExternalWsEndpoint.Map(app);
    // 抖音 sidecar 的通道端点（S3-E）：未启用时端点内部直接 404
    WsChannelEndpoint.Map(app);

    SubscribeAgentEvents(app.Services);

    await LogStartupSummaryAsync(app.Services, options, databasePath);

    await app.RunAsync();
    return 0;
}

/// <summary>
/// 订阅 Agent 事件（§8.3：漂移 / 降级要能被看见）。
/// </summary>
/// <remarks>
/// M1 的消费者就是日志；M2 客户端接上 <c>WS /events</c> 后，
/// 再加一个订阅者把事件转成帧即可 —— **发布点不用改**。
/// </remarks>
static void SubscribeAgentEvents(IServiceProvider services)
{
    var bus = services.GetRequiredService<IEventBus>();

    bus.Subscribe<DriftDetectedEvent>(e => Log.Warning(
        "Agent 事件：指令遵循漂移 {Kind}/{Detail}（会话 {SessionId}）",
        e.Kind, e.Detail, e.SessionId));

    bus.Subscribe<SendDegradedEvent>(e => Log.Warning(
        "Agent 事件：降级代发 {Count} 条（会话 {SessionId}）",
        e.SentCount, e.SessionId));
}

static async Task LogStartupSummaryAsync(
    IServiceProvider services, ServerOptions options, string databasePath)
{
    var gallery = services.GetRequiredService<ImageGallery>();
    var mode = options.Whitelist.Count > 0 ? "Whitelist" : "Blacklist（空=全放行）";

    // B6：NapCat 下线后不再有"通道地址"这回事 —— 打的是**驱动与平台**（官方通道的网关地址要
    // 靠 /gateway/bot 现取，不是配置项）。日志口径与 /status 的 platforms 一致：qqbot + douyin。
    Log.Information("QQ 通道=qq.driver:{Driver}（平台 {Platform}）模型={Model}",
        options.QqDriver, ZipperAIQQ.Channel.QqBot.QqBotChannel.PlatformName, options.LlmModel);
    Log.Information("数据库={Db}", databasePath);
    // 日志要说真话（2026-12-12 独立审查 P1-1）：这份名单现在种进**现役平台桶**
    // （qqbot；退役的 qq 也种一份，但那边已不收消息）。以前它种进 qq 桶 ——
    // 配了也不生效，而这条日志照样宣称在过滤，"配了不生效且无人报错"就是这么来的。
    Log.Information("过滤={Mode}（{Count} 条，作用于平台 {Platform}）",
        mode, options.Whitelist.Count, ZipperAIQQ.Channel.QqBot.QqBotChannel.PlatformName);
    Log.Information("发送限速={Interval} ms，连发 {Max} 条后冷却 {Cooldown} ms",
        options.SendIntervalMs, options.MaxConsecutive, options.CooldownMs);
    Log.Information("图库={Path}（发图用 [图:名字]，见 gallery_list）", gallery.DirectoryPath);
    Log.Information("人设文件={Path}", Path.GetFullPath(options.PersonaPath));
    Log.Information("权限：管理员 {Admins} 人 / 工具白名单 {Whitelist} 人；工作区={Workspace}；单文件上限 {Max} 字节",
        options.Admins.Count, options.ToolWhitelist.Count,
        Path.GetFullPath(options.WorkspacePath), options.FileMaxBytes);
    Log.Information("HTTP 端点=http://{Addr}（{Auth}）", options.HttpAddress,
        HttpAccessPolicy.IsLoopback(options.HttpAddress) ? "loopback 免验" : "非 loopback，token 强制");
    Log.Information("密钥环={Path}（**必须备份**：丢了则已存的 LLM key 全部解不开）",
        Path.GetFullPath(options.DataProtectionKeysPath));
    Log.Information("向量模型目录={Dir}", options.EmbeddingModelDirectory);

    // 历史指标已移到后台（StartupMetricsReport）：全量汇总曾让启动卡 75 秒
}
