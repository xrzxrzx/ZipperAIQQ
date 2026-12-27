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
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Throttling;
using ZipperAIQQ.Core.Events;
using ZipperAIQQ.Mail;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Ai;
using ZipperAIQQ.Server.Ai.DeepSeekTools;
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
using ZipperAIQQ.Storage.Ai;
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
    public static IServiceCollection AddZipperServices(
        this IServiceCollection services,
        ServerOptions options,
        string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // 配置本身也进容器：action / hosted service 需要读模型名、监听地址等
        services.AddSingleton(options);

        // ── 事件总线（Agent 事件：漂移 / 降级；M2 客户端接 WS 后订阅同一批事件）──
        services.AddSingleton<IEventBus>(sp => new EventBus(sp.GetRequiredService<ILogger>()));

        // 启动指标报告：后台跑，别阻塞端口就绪（2026-11-11 重启事故）
        services.AddHostedService<ZipperAIQQ.Server.Metrics.StartupMetricsReport>();

        // K-2：会话轮次协调器（同一会话串行 + 挂起等待 + 静默收轮）
        services.AddSingleton<ZipperAIQQ.Storage.Turns.ITurnLogStore, ZipperAIQQ.Storage.Turns.SqliteTurnLogStore>();
        services.AddSingleton(sp => new Orchestration.TurnCoordinator(
            new Orchestration.TurnOptions(),
            sp.GetRequiredService<ZipperAIQQ.Storage.Metrics.IMetricsStore>(),
            sp.GetRequiredService<ILogger>(),
            sp.GetRequiredService<ZipperAIQQ.Storage.Turns.ITurnLogStore>()));

        // ── M2-A：HTTP / WS 端点 ──
        // HttpAccessPolicy 构造时校验：非 loopback 无 token 直接抛，拒绝启动
        services.AddSingleton(_ => new HttpAccessPolicy(options.HttpAddress, options.HttpToken));
        services.AddSingleton<IApiAction, PingAction>();
        services.AddSingleton<IApiAction, GetStatusAction>();
        services.AddSingleton<IApiAction, ListSessionsAction>();
        services.AddSingleton<IApiAction, GetMessagesAction>();
        services.AddSingleton<IApiAction, GetMetricsAction>();
        // ── M2-B：运行配置（端点 + 角色映射 + 审计），key 加密在 Server 层完成 ──
        services.AddSingleton<IConfigStore, SqliteConfigStore>();
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();

        // ── 密钥收敛（问题记录 06 §5）：一把 key 走全链路 ──
        // MS DI 的解析顺序与注册顺序无关（只看"注册存在 + 生命周期可满足"），
        // 这里挨着 ISecretProtector 放纯粹是为了读起来连贯：provider 要的就是它和 IConfigStore。
        services.AddSingleton<IApiKeyStore, SqliteApiKeyStore>();
        services.AddSingleton<IDeepSeekKeyProvider, DeepSeekKeyProvider>();

        services.AddSingleton<IChatClientProvider, ChatClientProvider>();
        services.AddSingleton<RuntimeConfigService>();
        services.AddSingleton<IApiAction, GetConfigAction>();
        services.AddSingleton<IApiAction, SetConfigAction>();
        services.AddSingleton<IApiAction, SetApiKeyAction>();
        services.AddSingleton<IApiAction, GetAuditAction>();
        services.AddSingleton<IApiAction, GetSettingsAction>();
        services.AddSingleton<IApiAction, SetSettingsAction>();
        services.AddSingleton<IApiAction, GetStatsAction>();
        services.AddSingleton<IApiAction, GetBehaviorAction>();
        services.AddSingleton<IApiAction, SetBehaviorAction>();
        services.AddSingleton<IApiAction, GetPersonaAction>();
        services.AddSingleton<IApiAction, SetPersonaAction>();
        services.AddSingleton<IApiAction, SetGlobalPersonaAction>();
        services.AddSingleton<IApiAction, ClearPersonaAction>();
        services.AddSingleton<IApiAction, GetOwnerAction>();
        services.AddSingleton<IApiAction, SetOwnerAction>();
        services.AddSingleton<IApiAction, GetAccessAction>();
        services.AddSingleton<IApiAction, SetAccessAction>();

        // ── #28：工具 / 命令的策略目录与开关 ──
        // 第三类（平台 API / OneBot action 白名单）随 NapCat 一起下线（B6）：
        // <c>PolicyCategory.ChannelApi</c> 这个枚举值保留，只为读得懂库里既有的策略行，
        // 已经没有任何项会产出它。
        services.AddSingleton<IExecutionPolicy>(sp =>
        {
            var items = new List<PolicyItem>(ToolCatalog.All);

            items.AddRange(CommandCatalog.All.Select(c =>
                new PolicyItem(PolicyCategory.Command, c.Name, c.Label, c.MinRole)));

            return new ExecutionPolicy(
                sp.GetRequiredService<IRuntimeSettingsStore>(),
                items,
                sp.GetRequiredService<ILogger>());
        });
        services.AddHostedService<PolicyRefreshService>();
        services.AddSingleton<IApiAction, GetToolCatalogAction>();
        services.AddSingleton<IApiAction, SetToolPolicyAction>();

        // 系统提示词（与人设分开的基础行为规则）
        services.AddSingleton<IApiAction, GetSystemPromptAction>();
        services.AddSingleton<IApiAction, SetSystemPromptAction>();
        services.AddSingleton<IApiAction, ResetSystemPromptAction>();

        // #31：服务端日志检索（只读 logs/zipper-*.log）
        services.AddSingleton<ILogQuery>(sp => new FileLogQuery("logs", sp.GetRequiredService<ILogger>()));
        services.AddSingleton<IApiAction, QueryLogsAction>();

        // #36：重启（优雅停止 + 外部守护拉起）
        services.AddSingleton<IServerRestartService, ServerRestartService>();
        services.AddSingleton<IApiAction, RestartServerAction>();

        // 主人写入的唯一入口（setOwner action 与 /owner 命令共用）
        services.AddSingleton<OwnerService>();

        // B3：QQ 官方平台的身份（openid 主人认领状态机 + 手工放行清单）。
        // 官方平台没有好友 / 群列表 / 群成员列表（B0 §3.5 实测 400/404），
        // 所以「主人是谁」「哪些群放行」只能靠"首次认领 + 客户端口令确认"与"点选清单"。
        // 无条件注册（认领钩子只认 qqbot 的私聊；B6 之后 qqbot 是唯一的 QQ 通道）。
        services.AddSingleton<Identity.QqBotOwnerBinding>();
        services.AddSingleton<IApiAction, GetQqBotStatusAction>();
        services.AddSingleton<IApiAction, BindQqBotOwnerAction>();
        services.AddSingleton<IApiAction, SetQqBotScopeAction>();

        // B8（2026-12-13）：QQ 官方平台的 AppID / AppSecret 由客户端配（**QQ 是核心平台，不算第三方**，
        // 所以入口在「状态」页的「QQ 官方平台」卡片，不在「第三方平台」页）。
        // AppSecret 走 ISecretProtector 加密落库，启动时由 QqBotCredentials 回读（库 > 环境变量 > YAML）。
        services.AddSingleton<IApiAction, SetQqBotConfigAction>();

        // 自我身份（问题记录 02 #3）：通道发现 self_id 后持久化，并提供只读诊断
        services.AddSingleton<ISelfIdRegistry, SelfIdRegistry>();
        services.AddSingleton<SelfIdRecorder>();
        services.AddHostedService(sp => sp.GetRequiredService<SelfIdRecorder>());
        services.AddSingleton<IApiAction, GetSelfInfoAction>();

        // #38：网页搜索（与模型端点独立：自己的 baseUrl + 加密 key）
        services.AddHttpClient();
        services.AddSingleton<SearchOptionsService>();
        services.AddSingleton<IApiAction, GetSearchAction>();
        services.AddSingleton<IApiAction, SetSearchAction>();
        services.AddSingleton<IWebSearchProvider>(sp =>
        {
            var search = sp.GetRequiredService<SearchOptionsService>();

            return new DeepSeekWebSearchProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(DeepSeekWebSearchProvider)),
                ct => search.GetKeyAsync(ct),
                () => search.Current,
                sp.GetRequiredService<ILogger>());
        });

        // ── 全家桶媒体（B2-b）：OCR / TTS / ASR ──
        // 三个接口同源同 key：地址与旋钮来自 ai 配置节，key 走全局 provider（问题记录 06 §5）。
        // HttpClient 在这里定超时：OCR 一页 PDF 可能要几十秒，默认 100 s 太紧。
        services.AddSingleton(options.Ai);
        services.AddSingleton(sp =>
        {
            var http = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(nameof(OcrClient));
            http.Timeout = TimeSpan.FromSeconds(Math.Max(10, options.Ai.TimeoutSeconds));

            return new OcrClient(
                http,
                sp.GetRequiredService<IDeepSeekKeyProvider>(),
                options.Ai,
                sp.GetRequiredService<ILogger>());
        });
        services.AddSingleton(sp =>
        {
            var http = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(nameof(TtsClient));
            http.Timeout = TimeSpan.FromSeconds(Math.Max(10, options.Ai.TimeoutSeconds));

            return new TtsClient(
                http,
                sp.GetRequiredService<IDeepSeekKeyProvider>(),
                options.Ai,
                sp.GetRequiredService<ILogger>());
        });
        services.AddSingleton(sp =>
        {
            var http = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(nameof(AsrClient));
            http.Timeout = TimeSpan.FromSeconds(Math.Max(10, options.Ai.TimeoutSeconds));

            return new AsrClient(
                http,
                sp.GetRequiredService<IDeepSeekKeyProvider>(),
                options.Ai,
                sp.GetRequiredService<ILogger>());
        });
        services.AddSingleton<ZipperAIQQ.Agent.Media.IDeepSeekMediaClient, DeepSeekMediaClient>();

        // ── 全家桶用量记账（T2.7）：ToolCalls 表与 CallMetrics 分开，单位是页/字符/秒 ──
        services.AddSingleton<IToolCallStore, SqliteToolCallStore>();
        services.AddSingleton<ZipperAIQQ.Agent.Tools.IToolUsageSink, ToolUsageSink>();
        services.AddSingleton<IApiAction, GetToolUsageAction>();

        // ── 对话增强开关（T2.6）：运行期设置，改完重建 LLM 客户端 ──
        services.AddSingleton<DialogEnhanceService>();
        services.AddSingleton<IApiAction, GetDialogEnhanceAction>();
        services.AddSingleton<IApiAction, SetDialogEnhanceAction>();

        // ── 表达档位（B6）：运行期设置，Agent 每轮读快照；改完即时生效 ──
        // 同一个实例必须能按 Agent 侧窄接口解析出来 —— 两处各建一个会让「写入的」与「读到的」不是同一份。
        services.AddSingleton<Express.ExpressOptionsService>();
        services.AddSingleton<ZipperAIQQ.Agent.Express.IExpressSettingsSource>(
            sp => sp.GetRequiredService<Express.ExpressOptionsService>());
        services.AddSingleton<ZipperAIQQ.Storage.Express.IExpressSnapshotStore,
            ZipperAIQQ.Storage.Express.SqliteExpressSnapshotStore>();
        services.AddSingleton<IApiAction, GetExpressStatusAction>();
        services.AddSingleton<IApiAction, SetExpressLevelAction>();
        services.AddSingleton<IApiAction, RollbackExpressAction>();

        // ── 历史会话迁移（B6.5）：旧私聊的历史搬到官方平台 ──
        // 群聊不迁（官方没有"群号 ↔ group_openid"映射）：store 里对 qq:g* 一律拒绝。
        services.AddSingleton<ZipperAIQQ.Storage.Sessions.ISessionMigrationStore,
            ZipperAIQQ.Storage.Sessions.SqliteSessionMigrationStore>();
        // 主人绑定成功后的自动迁移（开关 qqbot.autoMigrateOwnerPrivateChat，默认开）。
        // 它只提供方法，**调用点**在 bindQqBotOwner 的成功路径上（QqBotActions.cs）。
        services.AddSingleton<Identity.QqBotOwnerMigration>();
        services.AddSingleton<IApiAction, PreviewSessionMigrationAction>();
        services.AddSingleton<IApiAction, MigrateSessionAction>();
        services.AddSingleton<IApiAction, RevertSessionMigrationAction>();

        // 图片（问题记录 03 #2）：下载字节 + 真实 MIME + GIF/WebP 首帧转 PNG
        services.AddHttpClient(nameof(HttpImageFetcher))
            .ConfigurePrimaryHttpMessageHandler(HttpImageFetcher.CreateSafeHandler);
        services.AddSingleton<IImageFetcher>(sp =>
        {
            var client = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(nameof(HttpImageFetcher));
            client.Timeout = TimeSpan.FromSeconds(8);
            return new HttpImageFetcher(client, sp.GetRequiredService<ILogger>());
        });
        services.AddSingleton<IImageConverter, SkiaImageConverter>();

        // 主人反馈（问题记录 03 #4）：指定通知抄送到主人私聊
        services.AddSingleton<OwnerFeedbackService>();
        services.AddSingleton<IApiAction, GetFeedbackAction>();
        services.AddSingleton<IApiAction, SetFeedbackAction>();

        // 外部 WS（问题记录 03 #5）：反向连入 + 正向连出（配置可客户端热改）
        services.AddSingleton<ExternalOptionsService>();
        services.AddSingleton<ExternalWsHub>();
        services.AddSingleton<ExternalCommandHandler>();
        services.AddHostedService<ForwardWsClient>();
        services.AddSingleton<IApiAction, GetExternalAction>();
        services.AddSingleton<IApiAction, SetExternalAction>();

        services.AddSingleton<ActionDispatcher>();
        services.AddSingleton<EventBroadcaster>();

        RegisterMail(services, options);

        // ── 第三方平台接入页（S3-F / 决策七）：平台总览 + 抖音配置读写 ──
        // 邮件账号的增删改直接用上面那批 mail action，不重复造一套。
        services.AddSingleton<IApiAction, GetPlatformsAction>();
        services.AddSingleton<IApiAction, SaveDouyinAction>();
        services.AddSingleton<IApiAction, PurgeSessionAction>();
        services.AddSingleton<IApiAction, GetDouyinLoginAction>();
        services.AddSingleton<IApiAction, StartDouyinLoginAction>();
        services.AddSingleton<IApiAction, SubmitDouyinChallengeAction>();
        services.AddSingleton<IApiAction, LogoutDouyinAction>();

        // ── M2-E：回复触发模式（FR-11）：every / mention / jev（判断失败降级 mention）──
        services.AddSingleton<IRuntimeSettingsStore, SqliteRuntimeSettingsStore>();
        // decisions 模型（Jev）判断客户端：OpenRouter /api/alpha/decisions
        services.AddSingleton(sp => new DecisionsJudgeClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(DecisionsJudgeClient)),
            sp.GetRequiredService<Serilog.ILogger>()));
        services.AddSingleton<IReplyModeDecider, ReplyModeDecider>();

        // ── M2-E：通知落库 + 可配置响应（FR-18，默认只记录）──
        services.AddSingleton<INoticeStore, SqliteNoticeStore>();
        services.AddSingleton<NoticeResponder>();

        // ── M2-C：命令系统（新增命令 = 新增一个类 + 这里加一行）──
        services.AddSingleton<ICommand, HelpCommand>();
        services.AddSingleton<ICommand, OwnerCommand>();
        services.AddSingleton<ICommand, StatusCommand>();
        services.AddSingleton<ICommand, PersonaCommand>();
        services.AddSingleton<ICommand, RememberCommand>();
        services.AddSingleton<ICommand, SearchCommand>();
        services.AddSingleton<ICommand, CompactCommand>();
        services.AddSingleton<ICommand, ResetCommand>();
        services.AddSingleton<ICommand, ForgetCommand>();
        services.AddSingleton<ICommand, ExportCommand>();
        services.AddSingleton<ICommand, PurgeCommand>();
        services.AddSingleton<ICommand, ModeCommand>();
        services.AddSingleton<ICommand, NoticeCommand>();
        services.AddSingleton<CommandRouter>();

        // ── 权限与工作区（M1-E / FR-6 / FR-7）──
        // PermissionGate 构造时就校验硬底线：越界配置直接拒绝启动（FR-6.6）
        services.AddSingleton<IPermissionGate>(_ => new PermissionGate());
        // 角色解析按平台（S3-C）：启动配置（环境变量 / YAML）只喂 qq，其余平台由 Program.cs 从库里灌
        services.AddSingleton<IRoleResolver>(_ =>
            new ConfiguredRoleResolver(options.Admins, options.ToolWhitelist, Access.AccessKeys.DefaultPlatform));
        services.AddSingleton(_ => new WorkspacePathResolver(options.WorkspacePath));

        // ── 存储 ──
        services.AddSingleton<ISqliteDatabase>(sp =>
            new SqliteDatabase(connectionString, sp.GetRequiredService<ILogger>()));
        services.AddSingleton<IMessageStore, SqliteMessageStore>();
        services.AddSingleton<IEmbeddingStore, SqliteEmbeddingStore>();
        services.AddSingleton<ISummaryStore, SqliteSummaryStore>();
        services.AddSingleton<IMetricsStore, SqliteMetricsStore>();
        services.AddSingleton<IScheduleStore, SqliteScheduleStore>();

        RegisterChannels(services, options);

        RegisterAgent(services, options);

        return services;
    }

    private static ChatFilterOptions BuildFilterOptions(ServerOptions options) =>
        options.Whitelist.Count > 0
            // 配了白名单：只收这些会话
            ? new ChatFilterOptions { Whitelist = options.Whitelist }
            // 没配：两份名单都空 = 全放行（首次跑通方便；生产请显式配名单）
            : new ChatFilterOptions();

    private static ChatAgentOptions BuildAgentOptions(ServerOptions options) => new()
    {
        // ⚠️ <b>刻意留 0</b>（P1-10 / A-22 方向性缺口）：<c>ChatAgentOptions</c> 是
        //    <c>sealed record</c> + <c>init</c> 属性，<c>ChatAgent</c> 每次发送前读的都是**那份快照**
        //    （<c>ZipperAIQQ.Agent/**</c>，本批次不改）。往这里灌启动值，就等于把运行期参数
        //    冻在进程启动那一刻：客户端把 1200 调小到 600，Agent 层仍按 1200 卡，
        //    用户看到的是"改完没反应"；而**调大**却生效 —— 方向相反的两个坑。
        //
        //    真正的限速**唯一执行点**是 <c>ThrottledMessageChannel</c>：它每次发送前从
        //    <see cref="ZipperAIQQ.Channel.Throttling.ISendRateOptionsSource"/> 现取参数，
        //    调大调小都立即生效。而它是**全局**最短间隔（跨会话），比原来的**会话级**节流更严，
        //    所以撤掉这一层不会让发得更快 —— 只是把"两个地方各卡一次"收成一个地方卡。
        //    同理，<c>HotWindowMessages</c> / <c>SelfId</c> 仍是启动值（它们本就是启动口径）。
        MinSendIntervalMs = 0,
        HotWindowMessages = options.HotWindowMessages,
        SelfId = options.SelfId,
    };

    /// <summary>
    /// 全局人设的兜底文案：<c>config/persona.md</c> **不存在、为空、或只有空白**时用它。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 2026-12-13 定：<c>config/persona.md</c> 不再随仓库分发（默认就是"没有这个文件"）。
    /// 人设是**部署方的口味**，不该由仓库替所有使用者选一个；源码里只留这一串保底，
    /// 让「什么都没配」的部署也能正常聊天，而不是起不来或者冷冰冰地不说话。
    /// </para>
    /// <para>
    /// 要真正的人设：在客户端「配置 → 人设」里写（会落到 <c>config/persona.md</c>），
    /// 或直接放一个非空的 <c>config/persona.md</c>。两条路都是"文件优先于这里"。
    /// </para>
    /// </remarks>
    private const string FallbackPersona = "你是一个聊天助手，用简短自然的中文回复。";

    /// <summary>读取全局人设文件；文件缺失或内容为空就用 <see cref="FallbackPersona"/>。</summary>
    private static Persona LoadGlobalPersona(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            var content = File.ReadAllText(fullPath);
            if (!string.IsNullOrWhiteSpace(content))
            {
                return new Persona(Path.GetFileNameWithoutExtension(fullPath), content.Trim());
            }
        }

        return new Persona("fallback", FallbackPersona);
    }
}
