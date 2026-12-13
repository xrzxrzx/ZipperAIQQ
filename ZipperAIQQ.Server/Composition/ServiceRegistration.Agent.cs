using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Embedding;
using ZipperAIQQ.Agent.Gallery;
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
    private static void RegisterAgent(IServiceCollection services, ServerOptions options)
    {
        // ── 向量与长期记忆 ──
        services.AddSingleton<IEmbeddingService>(_ =>
            new OnnxEmbeddingService(options.EmbeddingModelDirectory));
        services.AddSingleton(sp => new MemoryRetriever(
            sp.GetRequiredService<IEmbeddingService>(),
            sp.GetRequiredService<IEmbeddingStore>(),
            sp.GetRequiredService<IMessageStore>(),
            sp.GetRequiredService<IMetricsStore>(),
            sp.GetRequiredService<ILogger>()));

        // ── 图库（2026-12-13 起取代 QQ 系统表情表）──
        // 目录固定在工作区根的 gallery/：部署侧唯一声明的可写目录就是工作区，
        // 再造一个"图库路径"配置项只会多一处能配错的地方。
        services.AddSingleton(sp => new ImageGallery(
            sp.GetRequiredService<WorkspacePathResolver>().Root,
            sp.GetRequiredService<ILogger>()));

        // ── 人设（D4/D12）：全局来自文件，会话级可在运行时覆盖 ──
        var globalPersona = LoadGlobalPersona(options.PersonaPath);
        services.AddSingleton<IPersonaStore>(sp => new DefaultPersonaStore(
            sp.GetRequiredService<ISqliteDatabase>(), globalPersona));

        // ── 回复条数预算（B5）：启动值来自配置，运行期可热改（A-22）──
        // 为什么是"一个可变单例"而不是"每次 new 一份"：Agent 池构建时就把这份引用捕获走了，
        // 换对象等于要改 ChatAgent 的取用路径；改值（Apply）才能"改完立即生效"。
        services.AddSingleton(_ => new ZipperAIQQ.Agent.Length.ReplyLengthOptions(options.ReplyLength));
        services.AddHostedService<Configuration.ReplyLengthSettingsService>();

        // ── 模型：由运行配置驱动，可热替换（FR-8.4）──
        // 具体客户端由 IChatClientProvider 按库里的配置创建（ChatClientProvider），
        // 这里不再直接注册 IChatClient —— 那是个不可变单例，换端点只能重启。

        // ── 摘要（温层）：在后台把滑出热窗的旧对话压成一段话 ──
        services.AddSingleton(sp => new SummaryService(
            sp.GetRequiredService<IChatClientProvider>(),
            sp.GetRequiredService<IMessageStore>(),
            sp.GetRequiredService<ISummaryStore>(),
            sp.GetRequiredService<IMetricsStore>(),
            sp.GetRequiredService<ILogger>()));

        // ── Agent 池：一个聊天一个实例（D9）──
        services.AddSingleton<IChatAgentPool>(sp =>
        {
            var deps = new ChatAgentDependencies
            {
                Client = sp.GetRequiredService<IChatClientProvider>(),
                Channel = sp.GetRequiredService<IMessageChannel>(),
                Store = sp.GetRequiredService<IMessageStore>(),
                Gallery = sp.GetRequiredService<ImageGallery>(),
                Retriever = sp.GetRequiredService<MemoryRetriever>(),
                Summaries = sp.GetRequiredService<SummaryService>(),
                SummaryStore = sp.GetRequiredService<ISummaryStore>(),
                Personas = sp.GetRequiredService<IPersonaStore>(),
                Metrics = sp.GetRequiredService<IMetricsStore>(),
                Events = sp.GetRequiredService<IEventBus>(),
                PermissionGate = sp.GetRequiredService<IPermissionGate>(),
                Policy = sp.GetRequiredService<IExecutionPolicy>(),
                WebSearch = sp.GetService<IWebSearchProvider>(),
                ImageFetcher = sp.GetService<IImageFetcher>(),
                ImageConverter = sp.GetService<IImageConverter>(),
                // 全家桶媒体（B2-b）：未注册时 OCR / TTS 两个工具不出现
                Media = sp.GetService<ZipperAIQQ.Agent.Media.IDeepSeekMediaClient>(),
                // 媒体上传上限跟 ai.maxUploadBytes 走，**不要**用 FileMaxBytes（那个才 256 KiB）
                MediaUploadMaxBytes = options.Ai.MaxUploadBytes,
                // 全家桶用量记账（T2.7）：未注册时工具照常工作，只是不记账
                ToolUsage = sp.GetService<ZipperAIQQ.Agent.Tools.IToolUsageSink>(),
                // 邮件双通道（B3）：未装配时 mail_render / mail_raw 两个工具不出现
                MailReader = sp.GetService<ZipperAIQQ.Agent.Mail.IMailReader>(),
                // 抖音视频理解（B4）：未装配（或底座没连上）时两个视频工具不出现
                VideoReader = sp.GetService<ZipperAIQQ.Agent.Media.IVideoReader>(),
                // 抖音评论区（B5）：未装配（或底座没连上）时读评论工具不出现；
                // 写开关关着时回评论工具不出现
                CommentReader = sp.GetService<ZipperAIQQ.Agent.Comments.ICommentReader>(),
                CommentReplier = sp.GetService<ZipperAIQQ.Agent.Comments.ICommentReplier>(),
                Roles = sp.GetRequiredService<IRoleResolver>(),
                OwnerLookup = sp.GetRequiredService<ZipperAIQQ.Agent.IOwnerLookup>(),
                Workspace = sp.GetRequiredService<WorkspacePathResolver>(),
                FileMaxBytes = options.FileMaxBytes,
                Schedules = sp.GetRequiredService<IScheduleStore>(),
                // 平台专用工具（抖音）靠它按平台取联系人目录
                PlatformContacts = sp.GetRequiredService<IPlatformContacts>(),
                ChannelHealth = sp.GetRequiredService<ZipperAIQQ.Agent.IChannelHealthLookup>(),
                // B5：条数预算改成可配 + 可热改（同一个实例由 ReplyLengthSettingsService 刷新）
                ReplyLength = sp.GetRequiredService<ZipperAIQQ.Agent.Length.ReplyLengthOptions>(),
                ReplyModes = sp.GetRequiredService<ZipperAIQQ.Agent.IReplyModeDecider>(),
                // 表达档位（B6）：未注册时按日常档 = 与 B6 之前完全一致
                Express = sp.GetService<ZipperAIQQ.Agent.Express.IExpressSettingsSource>(),
                SteerQueues = sp.GetRequiredService<Orchestration.TurnCoordinator>().SteerQueueFor,
                Options = BuildAgentOptions(options),
                Logger = sp.GetRequiredService<ILogger>(),
            };

            var configs = sp.GetRequiredService<Storage.Config.IConfigStore>();
            var settings = sp.GetRequiredService<Storage.Settings.IRuntimeSettingsStore>();
            return new ChatAgentPool(chat => new ChatAgent(chat.SessionId, deps, configs, settings));
        });

        // ── 定时任务轮询（FR-14：数据库即队列，1 分钟精度，启动时补执行）──
        // G 批：到点投 Agent + 执行审计（谁决定发/不发/失败）
        services.AddSingleton<IScheduleExecutionStore, SqliteScheduleExecutionStore>();
        services.AddSingleton<IScheduleExecutor, ScheduleAgentExecutor>();
        services.AddSingleton<Api.IApiAction, Api.Handlers.GetScheduleExecutionsAction>();
        services.AddSingleton<Api.IApiAction, Api.Handlers.GetTurnLogsAction>();
        services.AddHostedService<SchedulePoller>();

        // ── 消息路由 ──
        services.AddHostedService<MessageRouter>();
    }
}
