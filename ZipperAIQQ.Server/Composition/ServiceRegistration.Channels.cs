using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Embedding;
using ZipperAIQQ.Agent.Llm;
using ZipperAIQQ.Agent.Memory;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Media;
using ZipperAIQQ.Agent.Search;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Channel.Throttling;
using ZipperAIQQ.Core.Events;
using ZipperAIQQ.Mail;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Server.Mail;
using ZipperAIQQ.Server.Api;
using ZipperAIQQ.Server.Api.Handlers;
using ZipperAIQQ.Server.Commands;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.External;
using ZipperAIQQ.Server.Feedback;
using ZipperAIQQ.Server.Identity;
using ZipperAIQQ.Server.Logs;
using ZipperAIQQ.Server.Media;
using ZipperAIQQ.Server.Notices;
using ZipperAIQQ.Server.Orchestration;
using ZipperAIQQ.Server.Process;
using ZipperAIQQ.Server.Reply;
using ZipperAIQQ.Server.Search;
using ZipperAIQQ.Server.Scheduler;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Settings;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Embeddings;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Mails;
using ZipperAIQQ.Storage.Notices;
using ZipperAIQQ.Storage.Metrics;
using ZipperAIQQ.Storage.Personas;
using ZipperAIQQ.Storage.Schedules;
using ZipperAIQQ.Storage.Summaries;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Server.Composition;

/// <summary>
/// 业务服务的装配。**这是唯一的组合根**，所有 new 都发生在这里或它调用的工厂里。
/// </summary>
/// <remarks>
/// 从 <c>Program.cs</c> 抽出来的理由很实际：装配逻辑混在启动流程里时，
/// 「改一个组件要动哪个文件」和「启动顺序」纠缠在一起，两边都难改。
/// 现在启动流程只关心顺序，装配只关心图。
/// </remarks>
public static partial class ServiceRegistration
{
    private static void RegisterChannels(IServiceCollection services, ServerOptions options)
    {
        // ── 接收过滤（S3-C：按平台分桶）──
        //
        // ⚠️ 种子必须种进**现役**平台桶（2026-12-12 独立审查 P1-1）：
        //    环境变量 / YAML 的 `whitelist` 是单平台时代的写法，那时只有 `qq`；
        //    B6 之后 `qq` 已无通道，种进那个桶等于**一条都不生效**，而空桶 = 全放行
        //    （ChatFilter 的口径：白/黑名单都空 = 全放行）—— 于是"配了白名单"与"没配"
        //    行为完全一样，启动日志却还在宣称在过滤。典型的静默失效。
        //
        //    现在两个桶都种：各自的读者不同。
        //      · 现役 QQ 平台（qqbot）→ 这份**真正生效**
        //      · 退役的 qq          → 只服务历史会话的过滤判定（不再收消息，但旧数据还在）
        //    库里按平台存的 `access.{platform}.*` 仍由 Program.cs 遍历目录表灌入并覆盖。
        services.AddSingleton<IChatFilter>(_ =>
        {
            var seeded = BuildFilterOptions(options);
            var filter = new ChatFilter(seeded, ZipperAIQQ.Agent.Security.ToolPlatforms.QqBotId);

            // 退役平台也种一份同样的名单：历史 `qq:` 会话若被别处判定，行为与从前一致
            filter.Update(Access.AccessKeys.DefaultPlatform, seeded);
            return filter;
        });

        // ── 通道（内层平台通道 + 外层节流）──
        // ⚠️ 这里**不再**注册 `IClientTransport` 单例（B7 ①）：
        //    NapCat 时代它的用途是"内层通道用的那条连接"，NapCat 下线后**没有任何通道拥有它**
        //    （官方通道自己 new 一条 ClientTransport，见下），却还有两个消费者按接口取它
        //    —— getStatus.channelConnected 与 WS `qq.state` 帧 —— 于是它们恒读 false。
        //    两个消费点已改为按平台取 `IRecoverableChannel.IsConnected`（见 `Api/ChannelConnectivity`），
        //    单例随之删除；留着它只会让人以为"服务端还连着一条 QQ 连接"。
        // 通道健康与看门狗：平台只实现 IRecoverableChannel，循环/退避/熔断共用一份
        services.AddSingleton(sp => sp.GetRequiredService<Configuration.ServerOptions>().ChannelReliability);
        services.AddSingleton(sp => sp.GetRequiredService<Configuration.ServerOptions>().Alerts);
        services.AddSingleton<ChannelHealthRegistry>();

        // B4：主动消息"先查后发"的预检（定时任务 / 告警 / 邮件汇总 / 外部代发 / 主人反馈共用同一份）。
        // 守卫对非 qqbot 平台一律放行，所以这里**无条件注册**（少一个会漂的分支）。
        services.AddSingleton<Channels.IProactiveSendGuard>(sp => new Channels.QqBotProactiveSendGuard(
            sp.GetService<QqBotChannel>(),
            sp.GetRequiredService<ILogger>()));

        // 告警：投递记录 + 主人跨平台账号镜像 + 投递服务（D 批）
        services.AddSingleton<Storage.Alerts.IAlertStore, Storage.Alerts.SqliteAlertStore>();
        services.AddSingleton<Storage.Owners.IOwnerAccountStore, Storage.Owners.SqliteOwnerAccountStore>();
        services.AddSingleton<Alerts.OwnerAlertService>();
        services.AddSingleton<Alerts.IAlertSink>(sp => sp.GetRequiredService<Alerts.OwnerAlertService>());

        // 余额采样 + 额度闸门（E 批）
        services.AddSingleton<Storage.Billing.IBalanceStore, Storage.Billing.SqliteBalanceStore>();
        services.AddSingleton<Billing.QuotaOptionsService>(sp => new(
            sp.GetRequiredService<Storage.Settings.IRuntimeSettingsStore>(),
            sp.GetRequiredService<Configuration.ServerOptions>().Quota,
            sp.GetRequiredService<ILogger>()));
        services.AddSingleton<Billing.IQuotaOptionsProvider>(sp => sp.GetRequiredService<Billing.QuotaOptionsService>());
        services.AddSingleton<Api.IApiAction, Api.Handlers.GetQuotaAction>();
        services.AddSingleton<Api.IApiAction, Api.Handlers.SetQuotaAction>();
        services.AddSingleton(sp => sp.GetRequiredService<Configuration.ServerOptions>().Billing);
        services.AddSingleton<Billing.ISpendReader, Billing.SpendReader>();
        services.AddHostedService<Billing.BalanceMonitor>();
        services.AddHttpClient(nameof(Billing.BalanceMonitor));
        services.AddSingleton<Api.IApiAction, Api.Handlers.GetAlertsAction>();
        // 看门狗盯的是**当前生效的那条 QQ 通道**。B6 之后只剩官方通道一条，
        // 所以不再是"按驱动二选一"，就是它。
        //
        // ⚠️ <c>IRecoverableChannel</c> 只许在**这一处**注册 QQ 那一条（P1-4）。
        //    <c>ChannelSupervisor</c> 收的是 <c>IEnumerable&lt;IRecoverableChannel&gt;</c>，
        //    同一个实例注册两次 → 起**两条恢复循环盯同一个对象**：
        //    日志每轮打两遍，<c>TryRecoverAsync</c> 还会并发跑（"循环在跑"与"连接已断"两个判断
        //    交错时，一边刚拉住 StartAsync，另一边又判断成该重连）。
        //    B6 预备提交当时在下面的官方通道块里又加了一次，就是这么撞上的 —— 别再往那儿加。
        services.AddSingleton<IRecoverableChannel>(sp => sp.GetRequiredService<QqBotChannel>());
        services.AddSingleton<ZipperAIQQ.Agent.IChannelHealthLookup, ChannelHealthLookup>();
        services.AddHostedService<ChannelSupervisor>();

        // ── QQ 官方通道底座（B1：鉴权 + 网关 + 事件映射 + 文本/图片出站）──
        // B6（NapCat 下线）之后它是**唯一**的 QQ 通道，无条件注册。
        services.AddHttpClient("qqbot");

        services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILogger>();
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("qqbot");
            var qqbot = sp.GetRequiredService<Configuration.ServerOptions>().QqBot;

            // ⚠️ 必须用**自己的** ClientTransport（容器里已没有 `IClientTransport` 单例可复用，B7 ①）：
            //    两个通道共用一个实例会互相覆盖 EventHandler —— 入站帧会全进错通道
            //    （且表现为"某一侧永远收不到消息"）。抖音那条走 sidecar，不经过这里。
            var transport = new ClientTransport(logger);

            var auth = new QqBotAuth(
                new QqBotTokenEndpoint(http, qqbot, logger),
                TimeSpan.FromSeconds(qqbot.TokenRefreshLeadSeconds));

            var api = new QqBotApiClient(http, qqbot, auth, logger);
            var uploader = new QqBotMediaUploader(api, TimeProvider.System, logger);

            return new QqBotChannel(qqbot, transport, auth, api, uploader, logger);
        });

        // sidecar 卡死看护（进程活着但 /ws/channel 迟迟连不回来）
        //
        // BUG-11（2026-12-13）：判据从「一根 WS」扩成四态（断开 / 静默 / 掉登录 / 页面崩），
        // 所以多喂它两样东西：活性口（静默时长）与重启实现（默认关，只告警）。
        // 三项都是**可选**注入：漏注册只会让对应那一态 / 动作降级，不会让看护起不来。
        services.AddSingleton(sp => sp.GetRequiredService<Configuration.ServerOptions>().SidecarHealth);
        services.AddSingleton<Channels.ISidecarRestarter, Channels.ProcessSidecarRestarter>();
        services.AddSingleton<Channels.ISidecarLiveness>(sp => sp.GetRequiredService<Channels.DouyinChannel>());
        services.AddHostedService<SidecarHealthMonitor>();

        // ── 抖音通道（S3-E / 决策二）：sidecar 连入后由 /ws/channel 调 AttachAsync ──
        // 关掉时也注册（端点会 404），只是不进复合通道、不进联系人注册表。
        // 配置走 DouyinOptionsService（S3-F）：客户端可改、立即生效；启动值来自 ServerOptions.Douyin。
        services.AddSingleton(sp => new DouyinOptionsService(
            sp.GetRequiredService<IRuntimeSettingsStore>(),
            options,
            sp.GetRequiredService<ISecretProtector>(),
            sp.GetRequiredService<ILogger>()));
        services.AddSingleton(sp => new Channels.DouyinChannel(
            sp.GetRequiredService<DouyinOptionsService>().Current.ToOptions(),
            // 会话过滤与 QQ 同一套（access.douyin.whitelist / blacklist，入口在「人员与名单」）
            sp.GetRequiredService<IChatFilter>(),
            sp.GetRequiredService<ILogger>(),
            // 语音转写（BUG-03）：不接线也能跑（语音段 Text 留 null），所以取不到就给 null
            sp.GetService<ZipperAIQQ.Channel.Audio.ISpeechTranscriber>()));

        // 登录相关 action 只依赖窄接口，不直接注入具体通道（换实现不用改 action）
        services.AddSingleton<Channels.IChannelLogin>(sp =>
            sp.GetRequiredService<Channels.DouyinChannel>());
        services.AddSingleton<IRecoverableChannel>(sp => sp.GetRequiredService<Channels.DouyinChannel>());

        // 视频媒体（B4）：取详情 / 抽帧 / 抽音的唯一入口。由通道实现（连接与 requestId 配对在它手里），
        // 消费者只认这个窄接口 —— 单测可以塞假实现，不必起 WS。
        services.AddSingleton<Media.IDouyinMediaSource>(sp =>
            sp.GetRequiredService<Channels.DouyinChannel>());

        // 视频理解（B4）：抽帧 + 拼音频 + 调 ASR。开关与上限来自 douyin.video* 配置。
        services.AddSingleton(sp => new Media.VideoReadService(
            sp.GetRequiredService<Media.IDouyinMediaSource>(),
            sp.GetRequiredService<ZipperAIQQ.Agent.Media.IDeepSeekMediaClient>(),
            sp.GetRequiredService<Configuration.ServerOptions>().Douyin.Video,
            sp.GetRequiredService<ILogger>()));
        services.AddSingleton<ZipperAIQQ.Agent.Media.IVideoReader>(sp =>
            sp.GetRequiredService<Media.VideoReadService>());

        // 评论区（B5）：同样是窄接口 + 由通道实现（连接与 requestId 配对在通道手里）。
        // 读评论要知道「抖音这边主人叫什么」才能判 `@主人`，所以把 IOwnerLookup 一起给它。
        services.AddSingleton<Douyin.IDouyinCommentSource>(sp =>
            sp.GetRequiredService<Channels.DouyinChannel>());

        // 写闸门（G3）：配额与留痕同一张表（DouyinWrites，schema v21）
        services.AddSingleton<Storage.Douyin.IDouyinWriteStore, Storage.Douyin.SqliteDouyinWriteStore>();
        services.AddSingleton<Douyin.IWriteGate, Douyin.WriteGate>();

        services.AddSingleton(sp => new Douyin.DouyinCommentService(
            sp.GetRequiredService<Douyin.IDouyinCommentSource>(),
            // 配置走运行期快照（客户端可改、保存即生效）；启动值 = 库 > server.yaml > 默认
            sp.GetRequiredService<DouyinOptionsService>(),
            sp.GetRequiredService<Douyin.IWriteGate>(),
            sp.GetRequiredService<ILogger>(),
            sp.GetService<ZipperAIQQ.Agent.IOwnerLookup>()));
        services.AddSingleton<ZipperAIQQ.Agent.Comments.ICommentReader>(sp =>
            sp.GetRequiredService<Douyin.DouyinCommentService>());
        services.AddSingleton<ZipperAIQQ.Agent.Comments.ICommentReplier>(sp =>
            sp.GetRequiredService<Douyin.DouyinCommentService>());

        // 联系人目录按平台注册（决策四第 6 条）：配置页 / 主人放行范围 / 平台专用工具都只认平台名。
        // ⚠️ 抖音**无条件**注册（S3-F 补）：之前按启动配置决定加不加，结果"客户端打开开关"不生效 ——
        //    注册表/复合通道是启动时定死的，运行时改不了。现在改成通道常驻、由快照决定收不收发不发。
        services.AddSingleton<IContactDirectoryRegistry>(sp =>
        {
            var map = new Dictionary<string, IContactDirectory>(StringComparer.OrdinalIgnoreCase)
            {
                [Channels.DouyinChannel.PlatformName] = sp.GetRequiredService<Channels.DouyinChannel>(),
                // QQ 官方通道（<c>qqbot</c>）：openid 语义，能力只有"单群信息"。
                // 目录表是"这个平台接没接"的唯一事实来源 —— B6 之后 QQ 只挂这一条。
                [QqBotChannel.PlatformName] = sp.GetRequiredService<QqBotChannel>(),
            };

            // ⚠️ <c>qq</c>（NapCat）**不再进目录表**（B6 / P1-5）：
            //    NapCat 已下线、根本没有这个通道实例；而 <c>OwnerScopeResolver</c> 会遍历目录里的
            //    所有平台并对非清单平台"扫群列表 + 群成员" → 每轮必抛
            //    <c>ChannelUnavailableException</c> → ① 每 60 秒一条 Warning（重试间隔）；
            //    ②「主人放行范围已更新」那条 10 分钟节奏的日志再也轮不到（失败即停在 60 秒重试分支）。
            //    历史 <c>qq:</c> 会话仍是**只读**数据：会话页 / 检索照旧能看（见 SessionNameResolver
            //    的 legacy 说明），只是不再出现在"平台接入"里。

            return new ContactDirectoryRegistry(map);
        });

        // Agent 层按平台取目录（抖音专用工具用）：同一个注册表，只是接口更窄
        services.AddSingleton<IPlatformContacts>(sp =>
            sp.GetRequiredService<IContactDirectoryRegistry>());

        // 会话显示名（#2）：好友昵称 / 群名，带 5 分钟缓存
        services.AddSingleton<ISessionNameResolver, SessionNameResolver>();

        // 主人查询（Agent 用）：复用 AccessSettings 的每平台口径 + 旧键回退
        services.AddSingleton<ZipperAIQQ.Agent.IOwnerLookup, AccessOwnerLookup>();

        // 语音转写（<c>ISpeechTranscriber</c>，BUG-03）：现役实现是 <c>AsrSpeechTranscriber</c>
        // —— 它把音频**地址**下载下来、转成 16 kHz WAV，再调 DeepSeek <c>/v1/tools/asr</c>。
        //
        // 历史：B6 之前的主路线是 NapCat 的 <c>fetch_ptt_text</c>（免费、走 QQ 侧的现成结果），
        // 随 NapCat 一起归档；<c>FallbackSpeechTranscriber</c> 是"先便宜后贵"的**两路串联**，
        // 它要求主 / 备两个实现同时在场 —— 主路线已经没了，硬套它只会得到一条永远走备份的链，
        // 所以这里直接注册唯一真实实现。
        //
        // ⚠️ 抖音语音没有 NapCat 那套"平台文件标识 / 本地原件路径"：
        //    <c>AudioClip</c> 只带 <c>Url</c>，取字节走 <c>AsrSpeechTranscriber</c> 自己的 HTTP 下载。
        //    但它的构造依赖里有个 <c>IAudioSource</c>（NapCat 时代"本地 silk 文件优先"的抓手），
        //    那个接口现在**没有任何生产实现** —— 不给实例整条链就装不起来。
        //    这里注册一个"永远取不到"的实现（见 <c>DouyinUrlOnlyAudioSource</c>）：
        //    比伪造一条本地路径诚实，且只在下载失败时才会被问到。
        services.AddSingleton<ZipperAIQQ.Channel.Audio.SpeechOptions>();
        services.AddSingleton<ZipperAIQQ.Channel.Audio.IAudioSource, DouyinUrlOnlyAudioSource>();
        services.AddSingleton<Ai.IAudioTranscoder, Ai.FfmpegAudioTranscoder>();
        services.AddSingleton<Ai.ISilkDecoder, Ai.NodeSilkDecoder>();
        services.AddSingleton<ZipperAIQQ.Channel.Audio.ISpeechTranscriber, Ai.AsrSpeechTranscriber>();

        // 主人放行范围（私聊 + 主人所在的群）：后台刷新，失败自动重试
        services.AddSingleton<OwnerScopeResolver>();
        services.AddSingleton<IOwnerScope>(sp => sp.GetRequiredService<OwnerScopeResolver>());
        services.AddHostedService(sp => sp.GetRequiredService<OwnerScopeResolver>());

        // ── 复合通道（S3-A / 决策三）：入站合并 + 出站按 ChatRef.Platform 路由 ──
        // 只包 IMessageChannel；邮件是 IMessageSource，由 MailPipeline 自己消费（不进这里）。
        // 节流仍包在**最外层**（设计 §S3-A）：那是"全局发送节奏"，与哪个平台无关。

        // 发送限速参数来源（B5）：每次发送前现取一次运行期值 —— 客户端改完不用重启（A-22）
        services.AddSingleton<ISendRateOptionsSource, SendRateOptionsSource>();

        services.AddSingleton<IMessageChannel>(sp =>
        {
            var channels = new List<IMessageChannel>();

            // QQ 这边只剩**一条**实现（B6：NapCat 下线）：官方通道。
            // 顺序即"主平台"—— 复合通道的 Platform 取第一位，所以它必须排在最前
            // （ChatAgent / 出站路由 / 平台标签都靠这个口径）。
            channels.Add(sp.GetRequiredService<QqBotChannel>());

            // 抖音是另一个 IMessageChannel：**常驻**注册（S3-F 补）。
            // 启不启用由 DouyinOptionsService 快照决定（入站丢弃 / 出站抛「已停用」），
            // 这样客户端改开关是**立即生效**的，不必重启服务。
            channels.Add(sp.GetRequiredService<Channels.DouyinChannel>());

            var composite = new Channels.CompositeMessageChannel(
                channels, sp.GetRequiredService<ILogger>());

            // 所有出站消息都过这里：全局最短间隔 + 连发冷却（跨会话共享）
            // + per-target 令牌桶与每日额度（按 ChatRef.SessionId 分账，B5）
            var rateOptions = new SendRateOptions
            {
                GlobalIntervalMs = options.SendIntervalMs,
                MaxConsecutive = options.MaxConsecutive,
                CooldownMs = options.CooldownMs,
                PerTargetPerMinute = options.SendPerTargetPerMinute,
                PerTargetPerDay = options.SendPerTargetPerDay,
                Burst = options.SendBurst,
            }.Normalize();

            // A-21：启动日志必须打得出现在**最终生效值**（"到底跑的是哪套"不能靠猜）
            sp.GetRequiredService<ILogger>().Information(
                "发送限流生效值（启动）：间隔={Interval}ms 连发上限={Consecutive}条 冷却={Cooldown}ms " +
                "每会话={PerMinute}条/分 {PerDay}条/天 突发={Burst}条",
                rateOptions.GlobalIntervalMs, rateOptions.MaxConsecutive, rateOptions.CooldownMs,
                rateOptions.PerTargetPerMinute, rateOptions.PerTargetPerDay, rateOptions.Burst);

            var throttled = new ThrottledMessageChannel(
                composite,
                sp.GetRequiredService<ISendRateOptionsSource>(),
                rateOptions);

            // 最外层统计真实发送结果 → 喂给健康状态机（熔断后快速失败）
            return new Channels.HealthTrackingMessageChannel(
                throttled,
                sp.GetRequiredService<ChannelHealthRegistry>(),
                sp.GetRequiredService<ILogger>());
        });

        // 配额余量的**只读**出口（B5 复检挂账 ①，方案 §6.1 要求 getQqBotStatus 带出配额余量）。
        // 真正的账本在 ThrottledMessageChannel 手里的 SendRateLimiter 上，最外层装饰器只负责
        // 把它转发出来（见 ISendQuotaReader）。装配里没有节流层时退回空实现 ——
        // 状态接口据此显示"未知"，而不是崩或伪造一份满额快照。
        services.AddSingleton<ISendQuotaReader>(sp =>
            sp.GetRequiredService<IMessageChannel>() as ISendQuotaReader ?? NullSendQuotaReader.Instance);

        // Q-9：官方平台「群消息接收」巡检（recv_msg_setting 必须是 all）。
        // 无条件注册；B6 之后官方通道是唯一 QQ 通道，所以启用位直接给 true
        // （保留参数是为了单测能造"未启用"的实例，与 IsEnabled 的既有口径一致）。
        services.AddHostedService(sp => new QqBotRecvSettingMonitor(
            sp.GetRequiredService<IRuntimeSettingsStore>(),
            sp.GetRequiredService<ILogger>(),
            sp.GetService<QqBotChannel>(),
            useOfficialQq: true,
            sp.GetService<Alerts.IAlertSink>(),
            TimeSpan.FromMinutes(options.QqBotRecvSettingCheckMinutes)));
    }

    /// <summary>
    /// 抖音语音的 <see cref="ZipperAIQQ.Channel.Audio.IAudioSource"/>：**永远取不到字节**。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 这个接口在 NapCat 时代的用途是「按 <c>record.data.file</c> / <c>record.data.path</c>
    /// 去取本地原件」。抖音侧根本没有这两样：入站的语音只有一个 CDN 地址，
    /// 取字节走 <c>AsrSpeechTranscriber</c> 自己的 HTTP 下载（URL 优先，这条实现只是兜底）。
    /// </para>
    /// <para>
    /// 所以它返回 <c>null</c> 是**如实回答**，不是偷懒：与其编一个不存在的本地路径让转写器去读，
    /// 不如让它立刻走"没有备用音频"的分支。
    /// </para>
    /// </remarks>
    private sealed class DouyinUrlOnlyAudioSource : ZipperAIQQ.Channel.Audio.IAudioSource
    {
        public Task<ZipperAIQQ.Channel.Audio.AudioBytes?> GetAudioAsync(
            string? fileId,
            string? filePath,
            CancellationToken ct = default) =>
            Task.FromResult<ZipperAIQQ.Channel.Audio.AudioBytes?>(null);
    }
}
