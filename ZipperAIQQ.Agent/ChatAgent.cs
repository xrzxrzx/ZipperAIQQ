using System.Diagnostics;
using Microsoft.Extensions.AI;
using Serilog;
using ZipperAIQQ.Agent.Events;
using ZipperAIQQ.Agent.Faces;
using ZipperAIQQ.Agent.Llm;
using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Agent.Express;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Agent.Steering;
using ZipperAIQQ.Agent.Memory;
using ZipperAIQQ.Agent.Reply;
using ZipperAIQQ.Agent.Search;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using System.Text;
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
public sealed class ChatAgent : IChatAgent
{
    private readonly IChatClientProvider _clients;
    private readonly IMessageChannel _channel;
    private readonly IMessageStore _store;
    private readonly FaceCatalog _faces;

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
        _faces = deps.Faces;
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

    private async Task<AgentRunResult> RunCoreAsync(
        AgentRunRequest request, SteerQueue? steerQueue, CancellationToken ct)
    {
        // K-3：本轮从引导队列取「运行中插进来的消息」
        using var steerScope = SteerContext.Bind(steerQueue);

        using var activity = AgentTelemetry.Source.StartActivity("agent.run");
        activity?.SetTag("session.id", SessionId);
        activity?.SetTag("chat.type", request.Chat.Type.ToString());

        // 通道熔断 + 非关键轮次：别再叫模型（发了也发不出去）
        if (TurnShortCircuit.ShouldSkip(
                _channelHealth?.IsChannelDown(request.Chat.Platform) == true,
                CallPurposeScope.Current))
        {
            activity?.SetTag("agent.shortcircuit", CallPurposeScope.Current.ToString());
            _logger.Warning(
                "通道 {Platform} 熔断中，跳过本轮（用途 {Purpose}，会话 {SessionId}）",
                request.Chat.Platform, CallPurposeScope.Current, SessionId);

            try
            {
                await _metrics
                    .RecordAsync(new MetricEntry(SessionId, "agent.shortcircuit", 0), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "记录短路指标失败");
            }

            return new AgentRunResult(null, 0);
        }

        // 会话从库恢复（M1-C 遗留的补做）：实例存活期内只做一次。
        // 放在打 hot.window 标签之前，否则标签永远显示 0。
        await EnsureHistoryLoadedAsync(request, ct).ConfigureAwait(false);

        activity?.SetTag("hot.window", _history.Count);

        // 长期记忆检索：热窗只覆盖最近几条，很久前提过的事要靠这个找回来。
        // 检索失败不影响本轮回复 —— 少点记忆总比不回复强。
        IReadOnlyList<Storage.Messages.StoredMessage> related = [];
        try
        {
            related = await _retriever
                .RetrieveAsync(SessionId, request.UserText, topK: 5, excludeRecentCount: _options.HotWindowMessages, ct: ct)
                .ConfigureAwait(false);
            activity?.SetTag("memory.retrieved", related.Count);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "检索失败（会话 {SessionId}），本轮不带长期记忆", SessionId);
        }
        // ── 人设（D4/D12）：会话级覆盖全局，完全替换而非叠加 ──
        var persona = await _personas
            .GetAsync(request.Chat.Platform, request.Chat.Type.ToString(), request.Chat.Id, ct)
            .ConfigureAwait(false);

        // 人设正文 + 名字前缀：只给【形象】/【性格】时模型不知道自己叫什么，
        // 会影响「我是谁」的回答（实测它自己编了个名字）。
        var personaText = BuildPersonaText(persona);

        // 锚点：首次锁定后**永不改动**，保证「最初设定」一直在最前方。
        // 但人设**被改过**时必须跟着更新 —— 否则锚点还是旧的，重注入里是新的人设，
        // 两条 system 互相打架，模型通常听第一条（实测：改了人设像没生效）。
        if (!string.Equals(_anchorPersona, personaText, StringComparison.Ordinal))
        {
            _anchorPersona = personaText;
            _logger.Information("人设已刷新（会话 {SessionId}）：{Name}", SessionId, persona.Name);
        }

        // 重注入内容 = 人设 + 摘要。
        // 摘要并进这里而不是单独占一条 system —— D4 要求人设 system 恰好两条，
        // 多一条会让人分不清哪个才是"角色设定"。
        var summary = await _summaryStore.GetAsync(SessionId, ct).ConfigureAwait(false);

        // 系统提示词（与人设分开）：客户端可改；没配就用内置默认
        var configuredPrompt = await _settings.GetAsync(SystemPrompts.StorageKey, ct).ConfigureAwait(false);
        var systemPrompt = string.IsNullOrWhiteSpace(configuredPrompt)
            ? SystemPrompts.Default
            : configuredPrompt.Trim();

        var reinject = new StringBuilder(personaText);
        if (summary is not null && !string.IsNullOrWhiteSpace(summary.Summary))
        {
            reinject.AppendLine().AppendLine()
                    .AppendLine("【之前对话的摘要（供理解上下文，不必逐条回应）】")
                    .Append(summary.Summary);
            activity?.SetTag("memory.summary", "yes");
        }

        // 能力声明：工具按角色隐藏时，模型会**幻觉**「我做了」——
        // 实测：普通成员被要求写文件，它回了「test2.txt 建好了」，实际什么都没建。
        // 所以必须**告诉它没有这个能力**，而不是让它自己猜（FR-6.4 的另一半）。
        var capabilityNote = BuildCapabilityNote(
            _roles.Resolve(request.Sender.UserId, request.Chat.Platform));
        if (capabilityNote.Length > 0)
        {
            reinject.AppendLine().AppendLine(capabilityNote);
        }

        // 基础行为规则（发消息 / 表情 / 记忆 / 工具 / 主动行为 / 语气）：
        // 统一由「系统提示词」提供，客户端可改写，默认值见 SystemPrompts.Default
        reinject.AppendLine().AppendLine(systemPrompt);

        // 关系段：光有"主人是 10001"这个号码，模型认不出这个人是谁
        // （实测它只会照着念号码，不会联想到"这是拉链"）—— 所以把**昵称 + 当前身份**都给出来
        reinject.AppendLine();
        reinject.Append(await BuildRelationshipNoteAsync(request.Sender.UserId, request.Chat.Platform, ct).ConfigureAwait(false));

        // 自我身份（问题记录 02 #3/#4）：模型不知道自己的账号，
        // 就会把「A 戳了 B」当成「有人在戳我」。
        // ⚠️ 按会话所在平台取（S3-A）：多平台下 QQ 号不能当成抖音的"我自己"。
        var selfId = _channel.SelfIdFor(request.Chat.Platform) ?? _options.SelfId;
        if (!string.IsNullOrWhiteSpace(selfId))
        {
            reinject.AppendLine().AppendLine()
                    .AppendLine($"【你自己是谁】你在 {PlatformLabel(request.Chat.Platform)} 上的账号是 {selfId}；" +
                                "这条会话里出现这个号，指的就是你本人。");
        }

        // 当前平台（S3-G / 决策十）：多平台后模型必须知道自己"在哪边说话"，
        // 否则用户问"你在哪"它答不上来，查历史时也分不清条目属于哪个平台。
        reinject.AppendLine()
                .AppendLine($"【你现在的平台】{request.Chat.Platform}" +
                            $"（会话 {request.Chat.SessionId}）。跨平台查到别的会话时，结果前面会标 [会话] 来源。");

        // ── 表达档位（B6）：轮次开头取一次快照，整轮自洽 ──
        // 中途取三次（规则段 / 预算 / 卫生）会出现「规则段是亲近、预算按日常算」的半套口径。
        var isOwner = _roles.Resolve(request.Sender.UserId, request.Chat.Platform) == Role.Owner;
        var isGroup = request.Chat.Type == ChatType.Group;
        var expressSettings = _express?.Current;
        var expressLevel = expressSettings is null
            ? ExpressLevel.Daily
            : ExpressLevelPolicy.Resolve(expressSettings, request.Chat.SessionId, isGroup);
        LogExpressLevel(expressSettings, expressLevel, isGroup, request.Chat.SessionId);

        // R-11 / J-1：本轮长度预算（场景由 JEV 模式 + 是否私聊/被 @ 决定，不额外调模型）
        var lengthBudget = await ResolveLengthBudgetAsync(request, selfId, ct).ConfigureAwait(false);
        if (lengthBudget is not null)
        {
            // B6：档位联动（只放大不缩小）—— 不联动的话，规则段放开了也会被预算当场掐回去
            lengthBudget = ReplyLengthPolicy.ApplyExpress(lengthBudget, expressLevel);

            // A-23 硬上限（独立审查 P1-6）：**单聊 + 官方 qqbot** 夹回 4 条以内。
            // 表达档位会把条数放大到 6/10，而官方单聊的被动回复上限是 4 次 ——
            // 放大的部分在官方单聊上必须还回去，否则"话说到一半被平台拒"。
            // 判据留在策略层，这里只传平台与会话类型，免得别的调用点忘了夹。
            lengthBudget = ReplyLengthPolicy.ApplyPrivateChatCap(
                lengthBudget, request.Chat.Platform, request.Chat.Type, _replyLength?.Current);

            reinject.AppendLine().AppendLine(
                $"【本轮长度预算】约 {lengthBudget.MaxChars} 字以内、最多 {lengthBudget.MaxMessages} 条。" +
                "超出的内容会被压缩甚至裁掉，所以先想把什么说清楚，别铺陈。");
        }

        // 表达自由规则段（B6）：与角色设定同级，紧贴当前消息 ——
        // 档位是「当前状态」，放进锚点会在长对话里过期（锚点只装「最初设定」）。
        if (expressSettings is not null)
        {
            reinject.AppendLine().AppendLine(
                PromptRules.ExpressLiberty(
                    expressLevel, isOwner, isGroup, expressSettings.CustomRules));
        }

        // 人设守卫（第 20 项）：每次重注入都带，位置紧贴当前消息 ——
        // 长对话里人设会被上下文稀释，靠这一条把它拉回来。
        // 主人有例外（问题记录 02 #2）：主人要求改设定/称呼/扮演时照做。
        // ⚠️ 用**角色解析**判主人（S3-C：每平台一套主人），不再读写死的 "owner.userId" ——
        //    那个键只代表 QQ，抖音会话里会把它的人也当主人。
        reinject.AppendLine().AppendLine(PromptRules.PersonaGuard(isOwner));

        var messages = new List<ChatMessage>
        {
            // ① 锚点 system：永远第一条
            new(ChatRole.System, _anchorPersona),
        };

        messages.AddRange(_history);

        // ② 重注入 system：紧邻当前消息之前。
        //    位置很关键 —— 放在历史前面就退化成"和锚点差不多远"，
        //    起不到「最近又提醒一次」的作用。
        messages.Add(new ChatMessage(ChatRole.System, reinject.ToString()));

        // 时间注入（FR-15）：每条消息带时间，且每次都给发送者双名
        var memoryBlock = BuildMemoryBlock(related);
        var userLine = $"[{BeijingTime.Format(request.Now)}] {request.Sender.DisplayName}：{memoryBlock}{RenderContent(request)}";
        messages.Add(await BuildUserMessageAsync(request, userLine, ct).ConfigureAwait(false));

        // send_message 绑定当前会话（模型无法指定发给谁）
        var sent = 0;
        _lastSendFailure = null;

        // ── 免拒绝校准（B6）：只扫**最终要发出去的文本**，只纠一次，二次命中照发 ──
        // 放在这里而不是工具内部：降级发送（sent==0 时代发）走的是另一条路，
        // 两条路必须过同一道闸，否则「调了工具的被纠、没调工具的不纠」。
        var hygieneRegenerated = false;

        async Task<string> HygieneAsync(string text, CancellationToken token)
        {
            if (expressSettings is null || string.IsNullOrWhiteSpace(text))
            {
                return text;
            }

            var scan = ExpressHygiene.Scan(text);
            if (!scan.Hit)
            {
                return text;
            }

            _express?.RecordHygieneHit(scan.Category!.Value);

            if (!ExpressHygiene.ShouldRegenerate(scan, expressLevel, expressSettings, hygieneRegenerated))
            {
                // 日常档 / 开关关 / 本轮已纠过：不再动它，但要留痕（A-23：校不准不空转）。
                // 日常档是默认值，命中又不会重生成 —— 打 Warning 等于让一个常用默认档每轮刷一条日志。
                if (expressLevel == ExpressLevel.Daily)
                {
                    _logger.Debug(
                        "免拒绝校准未纠正（日常档）：{Category}｜{Preview}", scan.Category, scan.Preview);
                }
                else
                {
                    _logger.Warning(
                        "免拒绝校准未纠正（档位 {Level}，已纠过 {Regenerated}）：{Category}｜{Preview}",
                        ExpressLevelText.ToLabel(expressLevel), hygieneRegenerated, scan.Category, scan.Preview);
                }

                return text;
            }

            hygieneRegenerated = true;
            _express?.RecordHygieneRegeneration();

            var regenerated = await RegenerateForExpressAsync(
                    text, expressSettings, expressLevel, isOwner, isGroup, token)
                .ConfigureAwait(false);
            if (regenerated is null)
            {
                // 重生成失败 → 照发原文：校准是锦上添花，丢了回合成事故
                return text;
            }

            var second = ExpressHygiene.Scan(regenerated);
            if (second.Hit)
            {
                _express?.RecordHygieneHit(second.Category!.Value);
                _logger.Warning(
                    "重生成后仍命中 {Category}，照发原文（会话 {SessionId}）：{Preview}",
                    second.Category, SessionId, second.Preview);
                return text;
            }

            return regenerated;
        }

        var tool = SendMessageTool.Create(
            _channel,
            _store,
            selfId ?? BotUserId,
            request.Chat,
            _options.MaxMessagesPerCall,
            ct => _sendThrottle.WaitAsync(_options.MinSendIntervalMs, ct),
            _faces,
            _metrics,
            n =>
            {
                sent += n;

                // BUG-06：工具路径的生效判据 —— 注入发生在模型调用**开头**，
                // 之后任何一次成功发送都说明模型看见并回应了那条插话。
                if (n > 0)
                {
                    steerQueue?.Commit();
                }
            },
            kind => _lastSendFailure = kind,
            lengthBudget,
            lengthBudget is null
                ? null
                : (text, maxChars, token) => CondenseAsync(text, maxChars, token),
            expressSettings is { HygieneEnabled: true } ? HygieneAsync : null);

        var chatOptions = new ChatOptions
        {
            Tools = BuildTools(request, tool),
            // 温度之类先不调，保持端点默认
        };

        ChatResponse response;
        try
        {
            using var purposeScope = CallPurposeScope.Begin(CallPurpose.UserReply);
            response = await CallLlmAsync(messages, chatOptions, "llm.call", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 取消是调用方的决定，不算失败 —— 否则会污染失败计数
            throw;
        }
        catch (LlmTimeoutException ex)
        {
            _logger.Warning(
                "模型调用超时（{Seconds}s，会话 {SessionId}），已中止本轮",
                ex.TimeoutSeconds, SessionId);
            await RecordLlmFailureAsync(ex).ConfigureAwait(false);
            await RecordMetricAsync("llm.timeout", ex.TimeoutSeconds * 1000.0).ConfigureAwait(false);
            return new AgentRunResult(null, 0);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "调用模型失败（会话 {SessionId}）", SessionId);
            await RecordLlmFailureAsync(ex).ConfigureAwait(false);
            return new AgentRunResult(null, 0);
        }

        var finalText = response.Text;

        // 空输出要有据可查：开了对话增强的 safety_check 时，命中风控的响应就是「output 为空」。
        // 本轮不会发任何消息（下面的 sent==0 分支不会触发），但日志里必须能看出是"拒答"而不是"卡死"。
        if (string.IsNullOrWhiteSpace(finalText))
        {
            _logger.Warning(
                "模型返回空输出（若开启对话增强 safety_check，通常是命中风控的拒答）—— 本轮不发消息（会话 {SessionId}）",
                SessionId);
        }

        // ══════ §8.3 指令遵循漂移：该调工具却没调 ══════
        // 检测信号是"可判定的"：这一轮一条都没发出去（sent == 0），却产出了文本。
        //
        // 硬规矩：**只在没有副作用时才重试**。sent == 0 说明本轮什么都没发出去，
        // 重跑整条链是安全的；一旦本轮已经发过消息，重跑就可能把同样的话再发一遍 ——
        // 宁可这一轮答得不好，也不能让消息重复。
        // 通道坏了：不再重试（模型说什么都发不出去），也别浪费一次调用
        var channelDown = _lastSendFailure is { } lastKind && SendFailureClassifier.IsChannelDown(lastKind);

        // 定时任务的沉默哨兵（BUG-10）：SKIP 是给程序的信号，不是要发的话。
        // 这里必须先拦：漂移重试会追加那句「请调用 send_message 把你要说的话真正发出去」，
        // 模型收到就顺手把 SKIP 当内容发了出去（生产实测）——不重试既省一次调用，也不会把哨兵逼成消息。
        // 只在定时任务作用域内生效：普通聊天里主人真的只回一句 SKIP，不该被吞。
        var silentInSchedule = IsScheduleSilence(finalText);

        if (!silentInSchedule && DriftRetryPolicy.ShouldRetry(sent, finalText, _lastSendFailure))
        {
            activity?.SetTag("drift.detected", "no_tool_call");
            PublishEvent(new DriftDetectedEvent(SessionId, BeijingTime.Now, "instruction", "no_tool_call"));

            messages.Add(new ChatMessage(ChatRole.User, DriftCorrectionPrompt));
            try
            {
                using var retryScope = CallPurposeScope.Begin(CallPurpose.DriftRetry);
                var retry = await CallLlmAsync(messages, chatOptions, "llm.retry", ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(retry.Text))
                {
                    finalText = retry.Text;
                }

                activity?.SetTag("drift.retry.sent", sent);
                _logger.Information(
                    "指令遵循漂移：已回填具体原因并重试 1 次（会话 {SessionId}），重试后发出 {Sent} 条",
                    SessionId, sent);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "漂移纠正重试失败（会话 {SessionId}），转入降级发送", SessionId);
            }
        }

        else if (channelDown)
        {
            // 通道坏了：这次不重试。日志留痕，便于对照「少烧了多少次调用」。
            activity?.SetTag("drift.skipped", "channel_down");
            _logger.Warning(
                "通道不可用（{Kind}），跳过漂移重试（会话 {SessionId}）",
                _lastSendFailure, SessionId);
        }

        // ══════ §8.3 降级：连续 2 次都没调工具 → 由我们代发 ══════
        // 兜底不是"随便发发"：表情照样解析、按空行分条，与 send_message 工具**同一套解析**。
        // （上一版这里直接拼 TextSegment，结果表情变字面量、几句话挤成一条 —— 实测抓到的 bug。）
        // 定时任务的沉默哨兵：SKIP 是给程序的信号，不是要发的话 —— 代发路径同样不能把它当正文发出去。
        if (!IsScheduleSilence(finalText) && sent == 0 && !string.IsNullOrWhiteSpace(finalText) && !channelDown)
        {
            var parts = MessageContentParser.SplitByBlankLine(finalText, _options.MaxMessagesPerCall);

            // A-23 硬上限（复检 P2）：代发路径此前只看 MaxMessagesPerCall(5)，不看本轮预算 ——
            // 官方单聊在"模型两次都没调工具、由我们代发"时仍可能发 5 条，越过 4 次被动回复上限。
            // 这里按同一套策略夹一次（判据留在 ReplyLengthPolicy，调用点只传值）。
            var envelope = new ReplyLengthBudget(
                MaxChars: int.MaxValue,
                MaxMessages: _options.MaxMessagesPerCall);
            var capped = ReplyLengthPolicy.ApplyPrivateChatCap(
                envelope, request.Chat.Platform, request.Chat.Type, _replyLength?.Current);
            if (capped.MaxMessages < parts.Count)
            {
                parts = parts.Take(capped.MaxMessages).ToList();
            }

            foreach (var part in parts)
            {
                // 降级路径同样要过免拒绝校准：它与工具路径是同一个用户可见结果
                var partText = await HygieneAsync(part, ct).ConfigureAwait(false);

                var segments = MessageContentParser.Parse(partText, _faces);

                // 这一条只含表外表情名 / 表情标记：解析后一个段都不剩。
                // 绝不能把标记原文当话发出去（BUG-9），也不能因此影响别的分条 —— 跳过这一条就好。
                if (segments.Count == 0)
                {
                    _logger.Debug(
                        "降级代发跳过一条空解析（会话 {SessionId}）：只含表情表里没有的表情名", SessionId);
                    continue;
                }

                // 会话级最小发送间隔（防风控）：不是"第几条之后才等"，而是每次真正发送前都排一次队
                await _sendThrottle.WaitAsync(_options.MinSendIntervalMs, ct).ConfigureAwait(false);

                if (await TrySendAsync(request.Chat, segments, ct).ConfigureAwait(false))
                {
                    sent++;

                    // BUG-06：代发路径同样算落地 —— 这条代发文本是在注入之后生成的
                    steerQueue?.Commit();
                }
            }

            activity?.SetTag("drift.degraded", "yes");
            PublishEvent(new SendDegradedEvent(SessionId, BeijingTime.Now, sent));
            _logger.Warning(
                "降级发送（会话 {SessionId}）：连续 2 次未调用工具，已代发 {Sent} 条",
                SessionId, sent);
        }

        // 更新历史
        _history.Add(new ChatMessage(ChatRole.User, userLine));
        // 定时任务的沉默哨兵不进历史：SKIP 不是"我说过的话"，
        // 留在历史里会让下一轮继续模仿它（生产上就是这么一轮轮传下去的）。
        if (!string.IsNullOrWhiteSpace(finalText) && !IsScheduleSilence(finalText))
        {
            _history.Add(new ChatMessage(ChatRole.Assistant, finalText));
        }

        TrimHistory();

        activity?.SetTag("messages.sent", sent);
        activity?.SetStatus(ActivityStatusCode.Ok);

        return new AgentRunResult(finalText, sent);
    }

    /// <summary>历史是否已经从库里加载过（实例存活期内只加载一次）。</summary>
    private Task? _historyLoadTask;

    /// <summary>
    /// 从库里恢复热窗历史（**实例存活期内只做一次**）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 重启后 <c>_history</c> 是空的，只靠摘要 + 检索，模型会把「最开始说过什么」
    /// 答成旧摘要。这就是「会话从库恢复」：照着最近 N 条把对话接上。
    /// </para>
    /// <para>
    /// ⚠️ 本轮这批消息**已经落库**（路由是先存再调），必须按 <c>EventId</c> 排除，
    /// 否则同一条消息会在「恢复的历史」和「本轮 userLine」里各出现一次。
    /// </para>
    /// </remarks>
    private Task EnsureHistoryLoadedAsync(AgentRunRequest request, CancellationToken ct)
    {
        return _historyLoadTask ??= LoadHistoryAsync(request, ct);
    }

    private async Task LoadHistoryAsync(AgentRunRequest request, CancellationToken ct)
    {
        try
        {
            var currentIds = request.Batch
                .Select(m => m.EventId)
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.Ordinal);

            // 多取批内条数，保证排除掉本批之后仍能凑满热窗
            var recent = await _store
                .GetRecentAsync(SessionId, _options.HotWindowMessages + Math.Max(1, request.Batch.Count), ct)
                .ConfigureAwait(false);

            var added = 0;
            foreach (var stored in recent)
            {
                if (stored.Message.EventId is { Length: > 0 } id && currentIds.Contains(id))
                {
                    continue;
                }

                _history.Add(ToHistoryMessage(stored));
                added++;
            }

            TrimHistory();

            if (added > 0)
            {
                _logger.Information("会话 {SessionId} 从库恢复历史 {Count} 条", SessionId, _history.Count);
            }
        }
        catch (Exception ex)
        {
            // 恢复失败就当没有历史：不能因为读库失败把对话卡死
            _logger.Warning(ex, "会话 {SessionId} 历史恢复失败，本轮从空历史开始", SessionId);
        }
    }

    /// <summary>把入库消息还原成给模型看的历史条目（格式与实时消息保持一致）。</summary>
    private static ChatMessage ToHistoryMessage(StoredMessage stored)
    {
        // 命令响应单独标注：它**不是 AI 说的话**（FR-9.4），
        // 不标注的话模型会把「/status 的输出」当成自己之前的发言。
        if (stored.IsCommand)
        {
            return new ChatMessage(ChatRole.User, $"[命令结果] {stored.Message.PlainText}");
        }

        var text =
            $"[{BeijingTime.Format(stored.Message.OccurredAt)}] {stored.Message.Sender.DisplayName}：{stored.Message.PlainText}";

        return new ChatMessage(stored.IsOutgoing ? ChatRole.Assistant : ChatRole.User, text);
    }

    /// <summary>
    /// 组装本次调用可用的工具：基础工具 + **按角色**可用的文件工具。
    /// </summary>
    /// <remarks>
    /// 不可用的工具**连 schema 都不给模型** —— 比「看得见但调不动」更省 token，也少试探。
    /// 但可见性**不是**唯一防线：每个文件工具执行前还会再过一次门禁。
    /// 过滤口径三层：**平台归属 → 策略开关 → 角色**。平台放最前，是因为它由会话本身决定，
    /// 不该靠人工去策略页里关（一台机器同时接两个平台时那种关法必然关错）。
    /// </remarks>
    private List<AITool> BuildTools(AgentRunRequest request, AIFunction sendMessage)
    {
        var context = new ToolCallContext
        {
            Chat = request.Chat,
            Sender = request.Sender,
            Role = _roles.Resolve(request.Sender.UserId, request.Chat.Platform),
        };

        var tools = new List<AITool>
        {
            sendMessage,
            ListFacesTool.Create(_faces),
        };

        tools.AddRange(FileTools.Create(context, _permissionGate, _workspace, _fileMaxBytes));
        tools.AddRange(ScheduleTools.Create(context, _permissionGate, _schedules));

        // 查历史：模型只看得到热窗那十几条，没有这个工具时它会瞎编"我们之前聊过…"
        // 跨会话搜索按权限给：这是读**别人的对话**，只给管理员/主人
        var canCrossSession = _permissionGate.IsAllowed(ToolCapability.CrossSessionHistory, context.Role);
        tools.AddRange(MessageTools.Create(_store, request.Chat, maxResults: 30, allowCrossSession: canCrossSession));

        // R-09 评估结论：先补跨会话语义召回（不建图）
        tools.AddRange(MemoryRecallTool.Create(_retriever, context, _policy));

        // 主动给别人发消息（管理员）：让 AI 能跨会话传话，而不只是被动回当前会话
        tools.AddRange(SendToOtherSessionTool.Create(
            _channel, _store, context, _permissionGate, _configs, maxResults: 10));

        // 平台信息查询 / 写资料（<c>query_napcat_api</c> / <c>poke_someone</c> / <c>set_my_signature</c>）
        // 已随 NapCat 归档下线（B6）：官方平台没有"任意 action 调用""戳一戳""改签名"这三样能力
        // （B0 实测 §3.5），留一个"调了必失败"的工具只会让模型把失败说成成功。
        // 跨平台通讯录（<c>query_contacts</c>）走独立的 <c>IPlatformContacts</c>，见下方。
        // 策略过滤（#28）：关掉的工具不给 schema；角色不够的也不给。
        // 可见性不是唯一防线 —— 每个工具执行前仍会再过一次门禁。
        if (_webSearch is { IsAvailable: true })
        {
            tools.AddRange(WebSearchTool.Create(_webSearch));
        }

        // 全家桶媒体（B2-b）：OCR / TTS。可用性与权限**双条件**，
        // 不可用就一个都不给 —— 与 web_search 同口径（宁可少让它试，也别让它反复撞墙）。
        if (_media is { } media && (media.OcrAvailable || media.TtsAvailable))
        {
            tools.AddRange(MediaTools.Create(
                context,
                _permissionGate,
                _workspace,
                _mediaUploadMaxBytes,
                media,
                _imageFetcher,
                request.Segments,
                _logger,
                _toolUsage));
        }

        // 邮件双通道（B3）：渲染画面 / 原文直读。未装配时两个工具都不出现；
        // 装配了也按能力码分流 —— 渲染缺（外置件没了）就只给原文那一个。
        if (_mailReader is { } mailReader)
        {
            tools.AddRange(MailTools.Create(
                context, _permissionGate, mailReader, _configs, _logger));
        }

        // 抖音视频理解（B4）：抽帧 / 人声转写。底座没连上时 CanRead=false，两个工具都不出现；
        // ASR 缺（没 key / 关了开关）时只给抽帧那一个。
        if (_videoReader is { } videoReader)
        {
            tools.AddRange(VideoTools.Create(videoReader, context, _permissionGate, _logger));
        }

        // 抖音评论区（B5）：读评论 + 回评论。底座没连上时 CanRead=false，工具不出现；
        // 写开关关着时 CanReply=false，回评论工具不出现（模型连"能不能回"都看不见）
        if (_commentReader is { } commentReader)
        {
            tools.AddRange(CommentTools.Create(
                commentReader, _commentReplier, context, _permissionGate, _configs, _logger));
        }

        // 平台专用工具（决策五 / S3-E）：抖音侧要单独的数据源（sidecar 的 query.contacts），
        // 所以按平台取目录；取不到（抖音未接入）这组工具**不出现**，而不是出现后报错。
        if (_platformContacts is not null)
        {
            tools.AddRange(DouyinTools.Create(_platformContacts, context, _policy));

            // I-2：跨平台通讯录（所有平台的人/群汇总，带平台标签）
            tools.AddRange(CrossPlatformTools.Create(_platformContacts, context, _policy));
        }

        var allowed = new List<AITool>(tools.Count);
        foreach (var tool in tools)
        {
            // 平台专用工具（抖音的好友 / 群 / 视频 / 评论区）只在自己的平台上给模型看。
            // 为什么必须在**可见性**这层拦：抖音会话下复合通道的 IContactDirectory 是转发
            // QQ 主平台的，工具会被原样塞进列表 —— 模型于是以为"这儿也能查抖音好友"，
            // 调用失败了它还会把失败当成功回给用户（幻觉成功）。连 schema 都不给，就没有这个念头。
            // 平台 + 能力**两道**判据（独立审查 P1-7 / A-8）：
            // 平台位回答"这类工具属不属于这个平台"；能力位回答"这条通道真的做不做得到"。
            // ⚠️ 必须用 CapabilitiesFor(platform) 而不是 Capabilities —— 后者是复合通道的
            //    **并集**：复合通道里若有一条带 Face 的通道，并集就会带上 Face，
            //    没有表情表的会话里照样漏出表情工具，模型调了才发现发不出去（A-8 等于没做）。
            if (!ToolCatalog.IsAvailableOn(
                    tool.Name,
                    request.Chat.Platform,
                    _channel.CapabilitiesFor(request.Chat.Platform)))
            {
                continue;
            }

            var capability = ToolCatalog.CapabilityOf(tool.Name);
            var fallback = capability is null ? Role.Normal : PermissionGate.DefaultRoleOf(capability.Value);

            if (!_policy.IsEnabled(PolicyCategory.Tool, tool.Name))
            {
                continue;
            }

            if (context.Role < _policy.MinRole(PolicyCategory.Tool, tool.Name, fallback))
            {
                continue;
            }

            allowed.Add(tool);
        }

        return allowed;
    }

    /// <summary>
    /// 「你和当前说话的人是什么关系」—— 主人是谁、现在这个人是不是主人。
    /// </summary>
    /// <remarks>
    /// 只给号码不够：模型知道「主人是 10001」，但不会把它和好友列表里的
    /// 「拉链」对应起来，于是对话里完全不认人（实测）。
    /// 所以这里同时给**昵称**和**当前身份判断**。
    /// </remarks>
    private async Task<string> BuildRelationshipNoteAsync(
        string senderId,
        string platform,
        CancellationToken ct)
    {
        string? ownerId = null;
        string? ownerName = null;

        // 优先走注入的 IOwnerLookup（Server 用 AccessSettings 实现：每平台一套 owner + 旧键回退）。
        // 老逻辑直接读死键 owner.userId —— 那只代表 QQ，抖音会话里主人永远认不出来（2026-10-28 实测）。
        if (_ownerLookup is not null)
        {
            try
            {
                (ownerId, ownerName) = await _ownerLookup.GetAsync(platform, ct).ConfigureAwait(false);
            }
            catch
            {
                // 查不到就当没设主人，不影响这一轮对话
            }
        }
        else
        {
            try
            {
                ownerId = await _settings.GetAsync("owner.userId", ct).ConfigureAwait(false);
                ownerName = await _settings.GetAsync("owner.name", ct).ConfigureAwait(false);
            }
            catch
            {
                // 读不到就当没设主人
            }
        }

        var hasOwner = !string.IsNullOrWhiteSpace(ownerId);

        // 「是不是主人」以**角色解析**为准（每平台一套）；id 相等只是兜底，
        // 万一角色还没加载出来也能认出本人。
        var isOwner = hasOwner &&
            (string.Equals(senderId, ownerId, StringComparison.Ordinal) ||
             _roles.Resolve(senderId, platform) == Role.Owner);

        var ownerLabel = string.IsNullOrWhiteSpace(ownerName) ? "（未命名）" : ownerName;

        var sb = new StringBuilder();
        sb.AppendLine("【你和当前说话的人的关系】");
        sb.Append(PromptRules.Relationship(hasOwner, isOwner, ownerLabel, ownerId));

        // 明确"当前这个人的身份"：只写"主人是 X"不够 —— 换个会话模型就分不清眼前这位是谁，
        // 于是把主人当陌生人（2026-10-28 用户实测：其他会话里"不认识我"）。
        var role = _roles.Resolve(senderId, platform);
        var roleLabel = role switch
        {
            Role.Owner => "主人（你自己人，要认得、要有称呼）",
            Role.Admin => "管理员（可以指挥你的常客，但不是主人）",
            _ => "普通成员 / 陌生人（按人设正常应对，别当成熟人）",
        };

        sb.AppendLine().Append($"【当前说话的人】{senderId} —— 在这套配置里是：{roleLabel}");

        // R-08：主人的跨平台账号一次给全 —— 否则模型被问「我那个群」时只会看当前平台。
        if (_ownerLookup is not null)
        {
            try
            {
                var accounts = await _ownerLookup.GetAllAsync(ct).ConfigureAwait(false);
                if (accounts.Count > 1)
                {
                    sb.AppendLine().Append("【主人账号（跨平台）】")
                      .Append(string.Join("；", accounts.Select(a =>
                          $"{a.Platform}: {a.OwnerName ?? a.OwnerId}（{a.OwnerId}）")))
                      .Append("。跨平台找人 / 查群时按平台标识区分。");
                }
            }
            catch
            {
                // 查不到就当没有：不能因为跨平台联想失败影响本轮回复
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>算本轮预算；关掉（Enabled=false）返回 null = 回退到只看软提示。</summary>
    private async Task<ReplyLengthBudget?> ResolveLengthBudgetAsync(
        AgentRunRequest request, string? selfId, CancellationToken ct)
    {
        if (_replyLength is not { Enabled: true })
        {
            return null;
        }

        // 可回退（J-3）：运行时开关 `reply.length.enabled=false` → 退回「只有软提示」的旧行为
        try
        {
            var flag = await _settings.GetAsync("reply.length.enabled", ct).ConfigureAwait(false);
            if (string.Equals(flag?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
        catch
        {
            // 读不到开关按启用处理
        }

        ReplyMode mode;
        try
        {
            mode = _replyModes is null
                ? ReplyMode.Every
                : await _replyModes.GetModeAsync(request.Chat.SessionId, ct).ConfigureAwait(false);
        }
        catch
        {
            mode = ReplyMode.Every;   // 读不到模式按最宽松处理，别因为判长度失败改变回复行为
        }

        var mentioned = request.Chat.Type == Channel.Models.ChatType.Private ||
                        (!string.IsNullOrWhiteSpace(selfId) && request.Segments
                            .OfType<Channel.Models.MentionSegment>()
                            .Any(m => string.Equals(m.UserId, selfId, StringComparison.Ordinal)));

        var scene = ReplyLengthPolicy.Decide(mode, request.Chat.Type, mentioned, request.UserText);
        return ReplyLengthPolicy.BudgetFor(scene, _replyLength);
    }

    /// <summary>
    /// 本轮档位留痕（A-19：日志里能核到本轮注入的是哪一档）。
    /// </summary>
    /// <remarks>
    /// 日常档且没有会话覆盖时**不打**：那是默认值，每轮一条等于刷屏；
    /// 非日常档量很小，而「改了档之后到底注入的是哪一档」正是要核的那几轮。
    /// </remarks>
    private void LogExpressLevel(
        ExpressSettings? settings, ExpressLevel level, bool isGroup, string sessionId)
    {
        if (settings is null)
        {
            return;
        }

        var overridden = settings.SessionOverrides.ContainsKey(sessionId);
        if (level == ExpressLevel.Daily && !overridden)
        {
            return;
        }

        _logger.Information(
            "表达档位：本轮注入 {Level}（来源 {Source}，{Scope}，会话 {SessionId}）",
            ExpressLevelText.ToLabel(level),
            overridden ? "会话覆盖" : isGroup ? "群上限/全局" : "全局",
            isGroup ? "群聊" : "私聊",
            sessionId);
    }

    /// <summary>免拒绝校准的重生成（B6）：让模型把同一件事换个说法说一遍。</summary>
    /// <remarks>
    /// <para>
    /// 只带「指令 + 规则段 + 这段话」三条，**不带整段上下文**：
    /// 上下文里的自我审查句式会把它重新带回来，而且那样一次重生成就是一次完整对话的钱。
    /// </para>
    /// <para>
    /// 但**必须带规则段**（档位）：只给「换个说法」会让重写句与人设 / 档位脱钩 ——
    /// 露骨档的一次校准反而把话写回平淡，那就成了「越校准越不放开」。
    /// </para>
    /// </remarks>
    private async Task<string?> RegenerateForExpressAsync(
        string text,
        ExpressSettings settings,
        ExpressLevel level,
        bool isOwner,
        bool isGroup,
        CancellationToken ct)
    {
        try
        {
            using var purpose = CallPurposeScope.Begin(CallPurpose.ExpressRewrite);

            var rules = PromptRules.ExpressLiberty(level, isOwner, isGroup, settings.CustomRules);

            var response = await _clients.Current.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, ExpressHygiene.RegenerateInstruction + "\n\n" + rules),
                    new ChatMessage(ChatRole.User, text),
                ],
                cancellationToken: ct).ConfigureAwait(false);

            var rewritten = response.Text?.Trim();
            return string.IsNullOrWhiteSpace(rewritten) ? null : rewritten;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "免拒绝校准重生成失败（会话 {SessionId}），照发原文", SessionId);
            return null;
        }
    }

    /// <summary>让模型把超长回复压缩到预算内（J-2；拍板选择「重写」而不是粗暴截断）。</summary>
    private async Task<string> CondenseAsync(string text, int maxChars, CancellationToken ct)
    {
        try
        {
            using var purpose = CallPurposeScope.Begin(CallPurpose.Compression);
            var response = await _clients.Current.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System,
                        "把用户给你的这段话压缩改写：保留要点与语气，不要新增内容，不要解释你在做什么。只输出改写后的正文。"),
                    new ChatMessage(ChatRole.User, "控制在 " + maxChars + " 字以内：" + Environment.NewLine + text),
                ],
                cancellationToken: ct).ConfigureAwait(false);

            var rewritten = response.Text?.Trim();
            return string.IsNullOrWhiteSpace(rewritten) ? text : rewritten;
        }
        catch
        {
            // 改写失败就退回原文，交给本地句末裁剪兜底
            return text;
        }
    }

    private static string BuildPersonaText(Persona persona)
    {
        var name = persona.Name?.Trim();

        // "persona" 是全局文件的默认名，不是真名，别写进 system
        var isDefaultName = string.IsNullOrWhiteSpace(name) ||
                            name.Equals("persona", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder();

        // ⚠️ 关键：人设是**行为指令**，不是背景资料。
        // 只贴一段「蓝发猫耳少女、说话简短」时，模型会把它当设定集存档，
        // 回复照样是标准问答腔（实测：问名字能答「小衣」，但语气完全没变）。
        sb.AppendLine("下面是你这个角色的设定。**它不是背景资料，是你说话的方式本身** ——");
        sb.AppendLine("语气、称呼、句子长短、用不用颜文字、有没有口头禅，都必须照着来。");
        sb.AppendLine("只描述外貌的条目（发色、衣服、身高）你自己心里知道就行，不必刻意说出来，"
                    + "但它暗示的气质要体现在语气里。");
        sb.AppendLine();

        if (!isDefaultName)
        {
            sb.AppendLine($"你的名字是「{name}」。别人问你是谁，就回答这个，不要编别的名字。");
            sb.AppendLine();
        }

        sb.Append(persona.Content);

        return sb.ToString();
    }

    /// <summary>
    /// 按角色生成「能力限制」说明，塞进重注入 system。
    /// </summary>
    /// <remarks>
    /// 工具不可见时**必须显式告知**，否则模型会编造"已完成" ——
    /// 这是实测抓到的：普通成员要求写文件，它回「test2.txt 建好了」，工作区空空如也。
    /// </remarks>
    /// <summary>平台的中文名（只用于给模型看的文字，未登记的平台原样返回）。</summary>
    /// <remarks>
    /// 文案只有一处（<see cref="ToolPlatforms.DisplayName"/>）：<c>qq</c> 与 <c>qqbot</c> 对用户都是「QQ」，
    /// 官方平台带括号注记，用来区分两套身份（QQ 号 vs 32 位 openid）。
    /// 这是**提示词**里的字，改它会牵动模型措辞 —— 正因如此才和客户端 UI 共用同一份，
    /// 免得"改了一边忘了另一边"；将来真要分叉就在本方法里分，不要另写一张表。
    /// </remarks>
    private static string PlatformLabel(string platform) => ToolPlatforms.DisplayName(platform);

    private string BuildCapabilityNote(Role role)
    {
        var missing = new List<string>();

        if (!_permissionGate.IsAllowed(ToolCapability.ReadFile, role))
        {
            missing.Add("读文件");
        }

        if (!_permissionGate.IsAllowed(ToolCapability.WriteFile, role))
        {
            missing.Add("写文件");
        }

        if (!_permissionGate.IsAllowed(ToolCapability.DeleteFile, role))
        {
            missing.Add("删除文件");
        }

        return missing.Count == 0
            ? string.Empty
            : $"【能力限制】你当前**没有**{string.Join("、", missing)}的能力（不是权限被拒，是这些工具根本没提供给你）。" +
              "被要求做这些事时，**明确说做不到**，不要声称已经完成。";
    }

    /// <summary>发 Agent 事件；订阅方抛异常不能反过来影响对话。</summary>
    private void PublishEvent<T>(T evt) where T : AgentEvent
    {
        try
        {
            _events.Publish(evt);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Agent 事件发布失败：{Event}", typeof(T).Name);
        }
    }

    /// <summary>
    /// §8.3 的纠正提示：必须说清**哪里不对** —— 只说「重新来」等于没说。
    /// </summary>
    private const string DriftCorrectionPrompt =
        "（系统提示）你上一条只输出了文本，**没有调用 send_message 工具**，所以对方一个字都没收到。\n" +
        "请调用 send_message 把你要说的话真正发出去；需要分几条说就分几条。";

    /// <summary>
    /// 一次模型调用 + 指标落库（耗时 / token）。
    /// </summary>
    /// <param name="metricKind">
    /// 指标分类：正常调用记 <c>llm.call</c>，漂移纠正的重试记 <c>llm.retry</c> ——
    /// 分开记才能看出「因为漂移多烧了多少次调用」。
    /// </param>
    private async Task<ChatResponse> CallLlmAsync(
        List<ChatMessage> messages,
        ChatOptions options,
        string metricKind,
        CancellationToken ct)
    {
        using var llmActivity = AgentTelemetry.Source.StartActivity("llm.call");
        llmActivity?.SetTag("llm.message.count", messages.Count);
        llmActivity?.SetTag("llm.kind", metricKind);

        var sw = Stopwatch.StartNew();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _options.LlmTimeoutSeconds)));

        ChatResponse response;
        try
        {
            response = await _clients.Current.GetResponseAsync(messages, options, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            sw.Stop();
            throw new LlmTimeoutException(Math.Max(10, _options.LlmTimeoutSeconds));
        }

        sw.Stop();

        llmActivity?.SetTag("llm.elapsed.ms", sw.ElapsedMilliseconds);
        llmActivity?.SetStatus(ActivityStatusCode.Ok);
        llmActivity?.SetTag("llm.input.tokens", response.Usage?.InputTokenCount);
        llmActivity?.SetTag("llm.output.tokens", response.Usage?.OutputTokenCount);

        // token 用量与耗时落库 —— 客户端要能看「哪类调用最慢 / token 烧多快 / 缓存命中多少」
        await _metrics.RecordAsync(new MetricEntry(
            SessionId,
            metricKind,
            sw.Elapsed.TotalMilliseconds,
            response.Usage?.InputTokenCount,
            response.Usage?.OutputTokenCount,
            response.Usage?.CachedInputTokenCount), ct).ConfigureAwait(false);

        return response;
    }

    /// <summary>
    /// 记一次「模型调用失败」。
    /// </summary>
    /// <remarks>
    /// 旧实现只写日志、不落指标 —— 于是「失败了多少次」在数据页永远看不见，
    /// 事故复盘只能翻日志。分类结果（<see cref="FailureKind"/>）也一并写日志，
    /// 方便区分「模型 5xx」和「报文被拒」。
    /// </remarks>
    /// <summary>记一条无 token 的指标（观测失败不影响功能）。</summary>
    private async Task RecordMetricAsync(string kind, double value)
    {
        try
        {
            await _metrics
                .RecordAsync(new MetricEntry(SessionId, kind, value))
                .ConfigureAwait(false);
        }
        catch
        {
            // 指标是观测
        }
    }

    private async Task RecordLlmFailureAsync(Exception exception)
    {
        var kind = SendFailureClassifier.Classify(exception);
        _logger.Warning("模型调用失败归类：{Kind}（会话 {SessionId}）", kind, SessionId);

        try
        {
            await _metrics
                .RecordAsync(new MetricEntry(SessionId, "llm.fail", 0), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "记录模型失败指标失败（会话 {SessionId}）", SessionId);
        }
    }

    /// <summary>
    /// 发送一条消息并落库（降级路径用）。
    /// </summary>
    /// <returns>是否成功发出；落库失败只记日志，不改变「已经发出去」这个事实。</returns>
    private async Task<bool> TrySendAsync(
        ChatRef chat,
        IReadOnlyList<MessageSegment> segments,
        CancellationToken ct)
    {
        var outgoing = new OutgoingMessage
        {
            Chat = chat,
            Segments = segments,
        };

        try
        {
            await _channel.SendAsync(outgoing, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "发送失败（会话 {SessionId}）", SessionId);
            return false;
        }

        try
        {
            await _store.AppendOutgoingAsync(
                outgoing,
                _channel.SelfIdFor(outgoing.Chat.Platform) ?? _options.SelfId ?? BotUserId,
                BeijingTime.Now,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 已发出，落库失败不改变事实
            _logger.Warning(ex, "落库失败（会话 {SessionId}）", SessionId);
        }

        return true;
    }

    /// <summary>
    /// 本轮文本是不是定时任务的沉默哨兵（<c>SKIP</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// SKIP 是**给程序的信号**，不是要发的话（BUG-10）：定时任务到点时模型用「只输出 SKIP」
    /// 表达"这没必要提醒"。没有这道闸，它会顺着漂移重试 / 降级代发 / 工具调用被真发出去。
    /// </para>
    /// <para>
    /// **只在定时任务作用域内**判：普通聊天里主人真的只回一句 SKIP，那是他的原话，不该被吞。
    /// </para>
    /// </remarks>
    private static bool IsScheduleSilence(string? text) =>
        ScheduleExecutionScope.IsActive && ReplySilence.IsSilence(text);

    /// <summary>热窗裁剪（M1-C 会换成真正的三层策略）。</summary>
    private void TrimHistory()
    {
        var max = Math.Max(2, _options.HotWindowMessages);
        if (_history.Count > max)
        {
            _history.RemoveRange(0, _history.Count - max);
        }
        }

    /// <summary>
    /// 把检索到的早期对话渲染成一段前置说明。
    /// </summary>
    /// <remarks>
    /// 明确标成「可能相关」而不是直接混进对话：模型需要知道这些是**参考材料**，
    /// 不一定都要回应，否则会把几天前的话当成本轮刚说的内容接上来。
    /// </remarks>
    private static string BuildMemoryBlock(IReadOnlyList<Storage.Messages.StoredMessage> related)
    {
        if (related.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("【可能相关的早期对话】（供参考，不一定要回应）");
        foreach (var item in related)
        {
            sb.Append('[').Append(BeijingTime.Format(item.Message.OccurredAt)).Append("] ")
              .Append(item.Message.Sender.DisplayName).Append('：')
              .AppendLine(item.Message.PlainText);
        }
        sb.AppendLine();
        sb.Append("【当前消息】");
        return sb.ToString();
    }

    /// <summary>
    /// 构建发给模型的当前消息。**有图片时走多模态**（deepseek-flash 支持视觉输入）。
    /// </summary>
    /// <remarks>
    /// 只对**当前消息**这样做：历史里的图片仍是 <c>[图片]</c> 占位。
    /// 否则每轮都要把所有历史图片重传一遍，token 会迅速烧光，
    /// 而且旧图对当前这轮几乎没有价值。
    /// </remarks>
    private async Task<ChatMessage> BuildUserMessageAsync(
        AgentRunRequest request, string textVersion, CancellationToken ct)
    {
        var hasImage = request.Segments.Any(s => s is ImageSegment { Url: not null });
        if (!hasImage)
        {
            return new ChatMessage(ChatRole.User, textVersion);
        }

        var contents = new List<AIContent>
        {
            new TextContent($"[{BeijingTime.Format(request.Now)}] {request.Sender.DisplayName}："),
        };

        foreach (var segment in request.Segments)
        {
            switch (segment)
            {
                case TextSegment text:
                    contents.Add(new TextContent(text.Text));
                    break;

                case FaceSegment face:
                    contents.Add(new TextContent(RenderFace(face)));
                    break;

                case RecordSegment record:
                    contents.Add(new TextContent(RecordDisplay.Render(record)));
                    break;

                case ImageSegment image when Uri.TryCreate(image.Url, UriKind.Absolute, out _):
                    contents.Add(await Media.ImageContentBuilder
                        .BuildAsync(image, _imageFetcher, _imageConverter, ct)
                        .ConfigureAwait(false));
                    break;

                case ImageSegment:
                    contents.Add(new TextContent("[图片]"));
                    break;

                case MentionSegment mention:
                    contents.Add(new TextContent("@" + mention.UserId + " "));
                    break;
            }
        }

        return new ChatMessage(ChatRole.User, contents);
    }

    /// <summary>
    /// 把消息片段渲染成 AI 能读的文本（表情会变成 [微笑] 这类名字）。
    /// </summary>
    /// <remarks>
    /// 不能直接用 PlainText —— 它只含文本段，表情会被静默丢掉，
    /// 表现出来就是「AI 读不了表情」。
    /// </remarks>
    private string RenderContent(AgentRunRequest request)
    {
        // 积压合并：把这一批里每条都渲染成一行，让模型看到完整上下文
        if (request.Batch.Count > 1)
        {
            var lines = request.Batch.Select(m =>
                "[" + BeijingTime.Format(m.OccurredAt) + "] " + m.Sender.DisplayName + "：" +
                RenderSegments(m.Segments, m.PlainText));
            return string.Join("\n", lines);
        }

        return RenderSegments(request.Segments, request.UserText);
    }

    private string RenderSegments(IReadOnlyList<MessageSegment> segments, string fallback)
    {
        if (segments.Count == 0)
        {
            return fallback;
        }

        var sb = new StringBuilder();
        foreach (var segment in segments)
        {
            sb.Append(segment switch
            {
                TextSegment text => text.Text,
                FaceSegment face => RenderFace(face),
                // 语音：**转写已在通道层完成**（FR-1.5），这里只负责呈现结果
                RecordSegment record => RecordDisplay.Render(record),
                // 历史里的图片：**当前消息**会把图作为 UriContent 传给模型（多模态），
                // 但历史回放只能给占位文本 —— 所以这里标"历史"，不要让它以为现在也看不见。
                ImageSegment => "[图片]",
                // 表情包：带上 emoji id，模型**原样复制**这个标记就能发回同一张
                MfaceSegment mface => string.IsNullOrEmpty(mface.EmojiId)
                    ? "[表情包:" + (mface.Summary ?? "动画表情") + "]"
                    : "[表情包:" + (mface.Summary ?? "动画表情") + "|emoji=" + mface.EmojiId + "]",
                MentionSegment mention => "@" + mention.UserId + " ",
                ReplySegment => string.Empty,
                _ => string.Empty,
            });
        }

        var rendered = sb.ToString().Trim();
        return rendered.Length > 0 ? rendered : fallback;
    }

    /// <summary>
    /// 把入站表情渲染成**模型能认出来的形式**。
    /// </summary>
    /// <remarks>
    /// ⚠️ 以前输出的是 <c>[笑哭]</c> —— 模型会把它当成普通方括号文字，
    /// 根本不知道「对方发了个表情」，因此既不会复读、也不会学着用（实测踩到）。
    /// 现在和出站格式统一成 <c>[表情:名字]</c>：模型看到就知道这是表情，
    /// 而且**可以直接照抄这个标记发回去**。
    /// </remarks>
    private string RenderFace(FaceSegment face)
    {
        var entry = _faces.GetById(face.Id);

        // 查不到名字时也要说清"这是个表情"，否则模型会以为消息里有段空白。
        // 带上 id：模型至少能原样复读同一个表情，排查时也能看出是哪一个（问题记录 #25）。
        return entry is null ? "[表情:" + face.Id + "]" : "[表情:" + entry.Name + "]";
    }

    // 语音段的渲染见 RecordDisplay（三种情形要分开，那段判断自带单测）
}
