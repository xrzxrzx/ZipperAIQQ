using System.Diagnostics;
using Microsoft.Extensions.AI;
using Serilog;
using ZipperAIQQ.Agent.Express;
using ZipperAIQQ.Agent.Gallery;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Agent.Llm;
using ZipperAIQQ.Agent.Memory;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Steering;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Core.Events;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Metrics;
using ZipperAIQQ.Storage.Personas;
using ZipperAIQQ.Storage.Schedules;
using ZipperAIQQ.Storage.Summaries;

namespace ZipperAIQQ.Agent;

/// <summary>
/// 一个聊天的执行体（需求 D9：一聊天一实例）。
/// </summary>
/// <remarks>
/// <para>同一实例内部**串行**（实例内一把锁）；不同会话并行。</para>
/// <para>
/// M1-B 的上下文是**最小版**：system + 最近 N 条历史 + 当前消息。
/// 三层压缩、检索、人设重注入分别在 M1-C / M1-D 做。
/// </para>
/// </remarks>
public sealed partial class ChatAgent : IChatAgent
{
    private readonly IChatClientProvider _clients;
    private readonly IMessageChannel _channel;
    private readonly IMessageStore _store;
    private readonly ImageGallery _gallery;

    /// <summary>会话级发送节流：保证两次真正发出去之间至少隔 MinSendIntervalMs。</summary>
    private readonly SendThrottle _sendThrottle = new();
    private readonly MemoryRetriever _retriever;
    private readonly SummaryService _summaries;
    private readonly ISummaryStore _summaryStore;
    private readonly IPersonaStore _personas;
    private readonly IMetricsStore _metrics;
    private readonly IEventBus _events;
    private readonly IPermissionGate _permissionGate;
    private readonly IExecutionPolicy _policy;
    private readonly Search.IWebSearchProvider? _webSearch;
    private readonly Media.IImageFetcher? _imageFetcher;
    private readonly Media.IImageConverter? _imageConverter;
    private readonly Media.IDeepSeekMediaClient? _media;
    private readonly int _mediaUploadMaxBytes;
    private readonly Tools.IToolUsageSink? _toolUsage;
    private readonly Mail.IMailReader? _mailReader;
    private readonly Media.IVideoReader? _videoReader;
    private readonly Comments.ICommentReader? _commentReader;
    private readonly Comments.ICommentReplier? _commentReplier;
    private readonly Storage.Config.IConfigStore _configs;
    private readonly Storage.Settings.IRuntimeSettingsStore _settings;
    private readonly IRoleResolver _roles;
    private readonly IChannelHealthLookup? _channelHealth;
    private readonly ReplyLengthOptions? _replyLength;
    private readonly IReplyModeDecider? _replyModes;
    private readonly IExpressSettingsSource? _express;
    private readonly Func<string, SteerQueue>? _steerQueues;

    /// <summary>按平台查主人（Server 用 AccessSettings 实现）；不传时退回旧键逻辑。</summary>
    private readonly IOwnerLookup? _ownerLookup;
    private readonly WorkspacePathResolver _workspace;

    /// <summary>按平台取联系人目录（S3-E）：抖音专用工具靠它判断"这个平台接没接"。</summary>
    private readonly Channel.IPlatformContacts? _platformContacts;
    private readonly int _fileMaxBytes;
    private readonly IScheduleStore _schedules;
    private readonly ChatAgentOptions _options;
    private readonly ILogger _logger;

    private readonly List<ChatMessage> _history = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// 人设锚点（D4 的第 1 条 system）：实例存活期间**永不改变**。
    /// </summary>
    /// <remarks>
    /// 它保证「最初设定」始终在上下文最前方；后面那条会随轮次刷新的重注入
    /// 负责「让模型最近又看到一次」。两条各司其职，缺一个都会慢慢漂。
    /// </remarks>
    private string? _anchorPersona;

    public ChatAgent(string sessionId, ChatAgentDependencies deps,
        Storage.Config.IConfigStore configs,
        Storage.Settings.IRuntimeSettingsStore settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(deps);

        SessionId = sessionId;
        _clients = deps.Client;
        _channel = deps.Channel;
        _store = deps.Store;
        _gallery = deps.Gallery;
        _retriever = deps.Retriever;
        _summaries = deps.Summaries;
        _summaryStore = deps.SummaryStore;
        _personas = deps.Personas;
        _metrics = deps.Metrics;
        _events = deps.Events;
        _permissionGate = deps.PermissionGate;
        _policy = deps.Policy;
        _webSearch = deps.WebSearch;
        _imageFetcher = deps.ImageFetcher;
        _imageConverter = deps.ImageConverter;
        _media = deps.Media;
        _toolUsage = deps.ToolUsage;
        _mailReader = deps.MailReader;
        _videoReader = deps.VideoReader;
        _commentReader = deps.CommentReader;
        _commentReplier = deps.CommentReplier;
        // 0 = 组合根没注入（测试或旧调用点）：按服务端的保守默认兜底，别退化成「1 字节上限」
        _mediaUploadMaxBytes = deps.MediaUploadMaxBytes > 0
            ? deps.MediaUploadMaxBytes
            : 20 * 1024 * 1024;
        _configs = configs;
        _settings = settings;
        _roles = deps.Roles;
        _channelHealth = deps.ChannelHealth;
        _replyLength = deps.ReplyLength;
        _replyModes = deps.ReplyModes;
        _express = deps.Express;
        _steerQueues = deps.SteerQueues;
        _ownerLookup = deps.OwnerLookup;
        _workspace = deps.Workspace;
        _platformContacts = deps.PlatformContacts;
        _fileMaxBytes = deps.FileMaxBytes;
        _schedules = deps.Schedules;
        _options = deps.Options;
        _logger = deps.Logger;
    }

    /// <summary>机器人自身标识（M1-B 用固定值；接真 self_id 后替换）。</summary>
    public const string BotUserId = "bot";

    public string SessionId { get; }

    /// <summary>
    /// 清空内存历史（<c>/reset</c>）：日志仍在库里，但本轮之后不再自动恢复。
    /// </summary>
    public void ResetHistory()
    {
        // 与 RunAsync 用同一把锁：避免清到一半又被追加
        if (!_lock.Wait(TimeSpan.FromSeconds(5)))
        {
            _logger.Warning("重置历史超时（会话 {SessionId}），跳过", SessionId);
            return;
        }

        try
        {
            _history.Clear();
            // 关键：标记为"已加载"，否则下次对话会从库里再捞回来
            _historyLoadTask = Task.CompletedTask;
        }
        finally
        {
            _lock.Release();
        }

        _logger.Information("会话 {SessionId} 上下文已重置", SessionId);
    }

    /// <summary>
    /// 把一次命令交互补进上下文：命令原话（user）+ 命令结果（user 侧，标 <c>[命令结果]</c>）。
    /// </summary>
    /// <remarks>
    /// 不这么做的话，命令交互只在**重启后从库恢复**时才可见；
    /// 当前会话里模型对"刚问过 /status"一无所知，下一轮容易接歪。
    /// </remarks>
    public void RememberCommand(string userMessage, string commandResponse)
    {
        if (string.IsNullOrWhiteSpace(commandResponse))
        {
            return;
        }

        if (!_lock.Wait(TimeSpan.FromSeconds(5)))
        {
            _logger.Warning("记录命令交互超时（会话 {SessionId}），跳过", SessionId);
            return;
        }

        try
        {
            _history.Add(new ChatMessage(ChatRole.User, $"[{BeijingTime.Format(BeijingTime.Now)}] {userMessage}"));
            _history.Add(new ChatMessage(ChatRole.User, $"[命令结果] {commandResponse}"));
            TrimHistory();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        var turn = Stopwatch.StartNew();

        // BUG-06：本轮绑定会话的引导队列。它是「插话有没有落地」的唯一记账处：
        // 发送成功 → Commit（生效）；轮末（含异常 / 超时提前返回）→ 把没落地的退回队列。
        var steerQueue = _steerQueues?.Invoke(SessionId);

        try
        {
            return await RunCoreAsync(request, steerQueue, ct).ConfigureAwait(false);
        }
        finally
        {
            // 放在释放锁之前：让退回的插话在下一轮开始前就已经在队列里
            RollbackUnusedSteer(steerQueue);
            turn.Stop();
            _lock.Release();
            await RecordTurnAsync(turn.Elapsed).ConfigureAwait(false);
            TriggerCompressionInBackground();
        }
    }

    /// <summary>
    /// 轮末兜底（BUG-06）：把「注入进去了、却一条消息都没发出去」的插话退回队列。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 退回而**不是**在这里代发：一条插话变成两条回复就是重复，用户会看到同一句话两遍。
    /// 退回队列后由轮次协调器（<c>TurnCoordinator</c>）收轮时并进 pending，
    /// 下一轮作为一条正常消息被真正回复 —— 这才是用户能看见的「插话有反应」。
    /// </para>
    /// <para>
    /// <see cref="SteerQueue.RollbackInFlight"/> 幂等：同一条插话只退一次，重复调返回空。
    /// 没绑定队列（测试 / 旧调用点）时整个方法是空操作。
    /// </para>
    /// </remarks>
    private void RollbackUnusedSteer(SteerQueue? steerQueue)
    {
        if (steerQueue is null)
        {
            return;
        }

        var unused = steerQueue.RollbackInFlight();
        if (unused.Count == 0)
        {
            return;
        }

        _logger.Information(
            "会话 {SessionId} 有 {Count} 条插话注入后没发出任何消息，已退回队列等下一轮回复",
            SessionId, unused.Count);
    }

    /// <summary>
    /// 记一次**整轮**耗时（含工具循环、漂移重试）。
    /// </summary>
    /// <remarks>
    /// 与 <c>llm.call</c> 分表记：那条是单次 HTTP 往返，这条是「用户实际等了多久」。
    /// 11-05 的「平均上万毫秒」争议正来自两者被混成一个平均值（问题记录 04 #3）。
    /// <para>
    /// 用 <see cref="CancellationToken.None"/>：请求被取消时这一笔仍要落库，
    /// 否则「超时/取消」的轮次会从统计里凭空消失。
    /// </para>
    /// </remarks>
    private async Task RecordTurnAsync(TimeSpan elapsed)
    {
        try
        {
            await _metrics
                .RecordAsync(
                    new MetricEntry(SessionId, "turn.total", elapsed.TotalMilliseconds),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "记录整轮耗时失败（会话 {SessionId}）", SessionId);
        }
    }

    private int _compressing;

    /// <summary>
    /// 本轮最后一次发送失败的原因（<c>send_message</c> 工具回填）。
    /// </summary>
    /// <remarks>
    /// 只用来回答一个问题：**这次「一条都没发出去」是不是通道的错**。
    /// 是的话就不该再调模型重试 —— 通道坏了，模型说什么都发不出去（11-05 每次循环白烧一次调用）。
    /// </remarks>
    private FailureKind? _lastSendFailure;

    /// <summary>
    /// 后台尝试压缩摘要。
    /// </summary>
    /// <remarks>
    /// **不 await**：压缩要调一次模型（1~2 秒），放在回复路径上会让人等两倍时间。
    /// 没到阈值时它自己会立刻返回，几乎零成本。
    /// <para>
    /// **用独立 CancellationToken**：不能用请求的 ct，
    /// 否则请求一结束压缩就被取消，摘要永远压不出来。
    /// </para>
    /// </remarks>
    private void TriggerCompressionInBackground()
    {
        // 同一实例同时只跑一个压缩任务
        if (Interlocked.CompareExchange(ref _compressing, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _summaries
                    .TryCompressAsync(SessionId, _options.HotWindowMessages, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "摘要压缩失败（会话 {SessionId}）", SessionId);
            }
            finally
            {
                Interlocked.Exchange(ref _compressing, 0);
            }
        }, CancellationToken.None);
    }

    /// <summary>历史是否已经从库里加载过（实例存活期内只加载一次）。</summary>
    private Task? _historyLoadTask;

    /// <summary>
    /// §8.3 的纠正提示：必须说清**哪里不对** —— 只说「重新来」等于没说。
    /// </summary>
    private const string DriftCorrectionPrompt =
        "（系统提示）你上一条只输出了文本，**没有调用 send_message 工具**，所以对方一个字都没收到。\n" +
        "请调用 send_message 把你要说的话真正发出去；需要分几条说就分几条。";
}
