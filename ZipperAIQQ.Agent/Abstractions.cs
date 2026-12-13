using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Agent;

/// <summary>一轮对话的输入。</summary>
public sealed record AgentRunRequest
{
    public required ChatRef Chat { get; init; }
    public required SenderInfo Sender { get; init; }
    public required string UserText { get; init; }

    /// <summary>
    /// 原始消息片段（含表情/图片等）。
    /// </summary>
    /// <remarks>
    /// UserText 只是纯文本，**看不到表情**；渲染上下文时要看这个。
    /// </remarks>
    public IReadOnlyList<MessageSegment> Segments { get; init; } = [];

    /// <summary>
    /// 同一批合并进来的多条消息（数量 &gt; 1 表示短时间内积压）。
    /// </summary>
    /// <remarks>
    /// 逐条触发会让 10 条消息变成 10 次模型调用；合并成一批只调一次，
    /// 而且更符合真人的反应（看到连发几条，一起回）。
    /// </remarks>
    public IReadOnlyList<IncomingMessage> Batch { get; init; } = [];
    public required DateTimeOffset Now { get; init; }
}

/// <summary>一轮对话的结果。</summary>
/// <param name="FinalText">模型产出的最终文本（可能为 null）。</param>
/// <param name="MessagesSent">本轮通过工具实际发出的条数（用于兜底判断）。</param>
public sealed record AgentRunResult(string? FinalText, int MessagesSent);

/// <summary>
/// 一个聊天一个实例的执行体（需求 D9）。
/// </summary>
/// <remarks>同一实例内部**串行**执行；不同会话并行。</remarks>
public interface IChatAgent
{
    string SessionId { get; }

    Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default);

    /// <summary>
    /// 清空内存里的上下文历史（<c>/reset</c>）。**日志不动**。
    /// </summary>
    /// <remarks>
    /// 清完还要把"已从库恢复"的标记置上 —— 否则下一次对话会重新把历史捞回来，等于没清。
    /// </remarks>
    void ResetHistory();

    /// <summary>
    /// 把一次命令交互记进上下文（**不触发模型调用**）。
    /// </summary>
    /// <remarks>
    /// 命令不走 <see cref="RunAsync"/>，不补进来的话，下一轮对话时模型完全不知道
    /// 「刚才用户问过 /status、系统答了什么」，会把上下文接歪。
    /// 命令响应按 <b>user 侧</b>记（<c>[命令结果]</c>），与从库恢复时的口径一致（FR-9.4）。
    /// </remarks>
    void RememberCommand(string userMessage, string commandResponse);
}

/// <summary>按会话取/建 agent 实例。</summary>
public interface IChatAgentPool
{
    IChatAgent GetOrCreate(ChatRef chat);
    int LoadedCount { get; }
}

/// <summary>
/// <see cref="ChatAgent"/> 的全部依赖。
/// </summary>
/// <remarks>
/// <para>
/// 打包成记录不是"为了好看"：构造参数到 10 个之后，每加一个能力
/// 都要改构造签名 + 判空 + 赋值 + 所有调用点，四份重复劳动。
/// </para>
/// <para>
/// 现在加能力只改这一个类型定义，调用点用对象初始化器即可。
/// </para>
/// </remarks>
/// <summary>
/// 查某平台通道是否处于熔断（Server 用 ChannelHealthRegistry 实现）。
/// </summary>
/// <remarks>
/// 放在 Agent 层的窄接口：Agent 不该知道「健康状态存在哪」，只需要回答「现在能不能发」。
/// </remarks>
public interface IChannelHealthLookup
{
    bool IsChannelDown(string platform);
}

public sealed record ChatAgentDependencies
{
    public required Llm.IChatClientProvider Client { get; init; }
    public required IMessageChannel Channel { get; init; }
    public required Storage.Messages.IMessageStore Store { get; init; }
    /// <summary>
    /// 图库（2026-12-13 起取代 FaceCatalog）：AI 能列、能发、能把入站图片存进来。
    /// </summary>
    public required Gallery.ImageGallery Gallery { get; init; }
    public required Memory.MemoryRetriever Retriever { get; init; }
    public required Memory.SummaryService Summaries { get; init; }
    public required Storage.Summaries.ISummaryStore SummaryStore { get; init; }
    public required Storage.Personas.IPersonaStore Personas { get; init; }
    public required Storage.Metrics.IMetricsStore Metrics { get; init; }

    /// <summary>
    /// 事件总线：漂移 / 降级等 Agent 事件走这里（§8.3）。
    /// </summary>
    public required Core.Events.IEventBus Events { get; init; }

    /// <summary>权限门禁（接缝 C，FR-6）。</summary>
    public required Security.IPermissionGate PermissionGate { get; init; }

    /// <summary>
    /// 按平台查主人（id + 昵称）；由 Server 用 <c>AccessSettings</c> 实现。
    /// </summary>
    /// <remarks>
    /// 可选：不传时退回"读旧键 <c>owner.userId</c>"的老逻辑
    /// （测试与旧调用点不必改；但那样只有 QQ 认得出主人）。
    /// </remarks>
    public IOwnerLookup? OwnerLookup { get; init; }

    /// <summary>工具 / 命令 / 平台 API 的开关与最低角色（#28/#29）。</summary>
    public required Security.IExecutionPolicy Policy { get; init; }

    /// <summary>通道健康查询（F-3）；未注册时不做短路。</summary>
    public IChannelHealthLookup? ChannelHealth { get; init; }

    /// <summary>回复长度预算（R-11 / J 批）；未注册时只留软提示。</summary>
    public Length.ReplyLengthOptions? ReplyLength { get; init; }

    /// <summary>JEV 模式（判长度场景用；只读模式，不触发模型调用）。</summary>
    public IReplyModeDecider? ReplyModes { get; init; }

    /// <summary>
    /// 表达档位（B6）：规则段注入 / 长度联动 / 免拒绝校准都靠它。
    /// </summary>
    /// <remarks>
    /// 未注册（单测或精简装配）时按**日常档**处理 —— 也就是「与 B6 之前完全一致」的行为，
    /// 新能力缺失不该让老部署变样。
    /// </remarks>
    public Express.IExpressSettingsSource? Express { get; init; }

    /// <summary>取某会话的引导队列（K-3）；未注册时不做 steer 注入。</summary>
    public Func<string, Steering.SteerQueue>? SteerQueues { get; init; }

    /// <summary>网页搜索（#38）；未注册时不给模型搜索工具。</summary>
    public Search.IWebSearchProvider? WebSearch { get; init; }

    /// <summary>图片下载（问题记录 03 #2）；未注册时图片只显示占位。</summary>
    public Media.IImageFetcher? ImageFetcher { get; init; }

    /// <summary>GIF/WebP 首帧转 PNG；未注册时按原格式投喂。</summary>
    public Media.IImageConverter? ImageConverter { get; init; }

    /// <summary>全家桶媒体接口（OCR / TTS / ASR）；未注册时这两个工具不出现。</summary>
    public Media.IDeepSeekMediaClient? Media { get; init; }

    /// <summary>
    /// 媒体上传上限（字节）。与 <c>FileMaxBytes</c> **分开**：那个是「读写文本文件」的旋钮（默认 256 KiB），
    /// 拿它卡图片会把一张正常的 1080p 截图直接拒掉。
    /// </summary>
    /// <remarks>
    /// **不给默认值**：唯一真相是服务端的 <c>ai.maxUploadBytes</c>（由组合根注入）。
    /// 这里再写一份 20 MiB，两个默认值迟早漂移；为 0 时 <see cref="ChatAgent"/> 按服务端的保守值兜底。
    /// </remarks>
    public int MediaUploadMaxBytes { get; init; }

    /// <summary>全家桶用量记账（T2.7）；未注册时工具照常工作，只是不记账。</summary>
    public Tools.IToolUsageSink? ToolUsage { get; init; }

    /// <summary>
    /// 邮件双通道（B3）：渲染画面 / 原文直读。
    /// </summary>
    /// <remarks>
    /// 未注册（邮件接入没开、或组合根没装配）时这两个工具**不出现** ——
    /// 与 web_search / OCR 同口径：宁可少让它试，也别让它反复撞一个不存在的能力。
    /// </remarks>
    public Mail.IMailReader? MailReader { get; init; }

    /// <summary>
    /// 抖音视频理解（B4）：抽帧 / 人声转写。
    /// </summary>
    /// <remarks>
    /// 未注册（浏览器底座没连上、或服务端没装配）时那两个工具**不出现**；
    /// 转写还要额外的 <c>AsrAvailable</c>，缺 ASR 时只给抽帧那一个。
    /// </remarks>
    public Media.IVideoReader? VideoReader { get; init; }

    /// <summary>
    /// 抖音评论区（B5）：读评论。
    /// </summary>
    /// <remarks>
    /// 未注册（浏览器底座没连上、或服务端没装配）时读评论工具**不出现**。
    /// 写回复走另一个接口（<c>ICommentReplier</c>），因为它默认是关的 ——
    /// 两个能力分开报，才不会出现「读得动就以为写得了」。
    /// </remarks>
    public Comments.ICommentReader? CommentReader { get; init; }

    /// <summary>
    /// 抖音评论区（B5）：回评论。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="CommentReader"/> 分开装配：写能力默认关（<c>douyin.commentWriteEnabled</c>），
    /// 关了就只有读工具，模型连"能不能回"都看不见 —— 它不会去试一个不存在的工具。
    /// </remarks>
    public Comments.ICommentReplier? CommentReplier { get; init; }

    /// <summary>角色解析（管理员 / 工具白名单 / 普通）。</summary>
    public required Security.IRoleResolver Roles { get; init; }

    /// <summary>
    /// 按平台取联系人目录（S3-E / 决策四）：抖音专用工具靠它判断"这个平台接没接"。
    /// </summary>
    /// <remarks>未注册（单平台部署）时为 <c>null</c>：平台专用工具一律不出现。</remarks>
    public Channel.IPlatformContacts? PlatformContacts { get; init; }

    /// <summary>会话工作区（路径穿越拦截，FR-7）。</summary>
    public required Security.WorkspacePathResolver Workspace { get; init; }

    /// <summary>单次读写大小上限（字节，FR-7.7）。</summary>
    public int FileMaxBytes { get; init; } = 256 * 1024;

    /// <summary>定时任务仓储（FR-14）。</summary>
    public required Storage.Schedules.IScheduleStore Schedules { get; init; }

    public required ChatAgentOptions Options { get; init; }
    public required Serilog.ILogger Logger { get; init; }
}
