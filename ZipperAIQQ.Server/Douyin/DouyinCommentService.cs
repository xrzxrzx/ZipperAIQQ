using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Comments;
using ZipperAIQQ.Server.Channels;

namespace ZipperAIQQ.Server.Douyin;

/// <summary>
/// 抖音评论区的实现（B5）：底座读评论 → 归一化 + 补「是否 @ 了主人」→ 交给 Agent。
/// </summary>
/// <remarks>
/// <para>
/// 分工：<see cref="IDouyinCommentSource"/> 负责「跟浏览器要东西」（页面导航 / 滚动 / DOM），
/// 本类负责「业务口径」—— 条数与页数上限、正文截断、<c>@主人</c> 判定、把缺失说成缺失。
/// </para>
/// <para>
/// **<c>@主人</c> 判定放在服务端**：它要知道「主人这个平台叫什么」，而主人配置在
/// <c>AccessSettings</c> 里（通过 <see cref="IOwnerLookup"/> 拿）。底座只管把 <c>@某某</c>
/// 原样抄回来，不猜谁是主人。
/// </para>
/// <para>
/// <b>判定不了就说判定不了</b>：主人昵称没配时 <c>MentionsOwner</c> 一律 <c>null</c>
/// （不是 <c>false</c>）—— <c>false</c> 是"确认没 @ 我"，<c>null</c> 是"我不知道谁是主人"，
/// 这两件事对模型的行为完全不同（前者可以放心略过，后者应该提醒主人去配）。
/// </para>
/// </remarks>
public sealed class DouyinCommentService : ICommentReader, ICommentReplier
{
    /// <summary>写闸门里的动作名（进 <c>DouyinWrites.Action</c>）。</summary>
    public const string ReplyAction = "commentReply";

    /// <summary>一次最多翻几页（与配置取小）。</summary>
    private const int HardMaxPages = 10;

    /// <summary>一次最多回几条（与配置取小）。</summary>
    private const int HardMaxComments = 100;

    /// <summary>单条评论进上下文的字符上限（超出截断并标注）。</summary>
    /// <remarks>
    /// 评论区里有人写长文（复制粘贴整段话）。一条 5000 字的评论就能把整轮上下文吃干，
    /// 而"大家在说什么"这个用途根本不需要全文。
    /// </remarks>
    private const int MaxCommentChars = 500;

    /// <summary>回复正文的长度上限（字符）：抖音评论框塞不下长文，长了要**先拒**而不是让它被截断。</summary>
    /// <remarks>
    /// 截断一条对外发言是最糟的处理方式：说出去的话被砍一半，比"没发"更容易得罪人。
    /// </remarks>
    private const int MaxReplyChars = 300;

    private readonly IDouyinCommentSource _source;
    /// <summary>
    /// 每次现取当前配置：客户端在「第三方平台 → 抖音」里改了开关 / 配额并保存后立即生效，不必重启。
    /// </summary>
    private readonly Func<DouyinCommentOptions> _optionsProvider;
    private readonly IWriteGate _gate;
    private readonly IOwnerLookup? _owner;
    private readonly ILogger _logger;
    /// <summary>同一服务实例内串行化「查闸门 → 提交 → 记账」，防止并发请求同时穿过同目标一次检查。</summary>
    private readonly SemaphoreSlim _replyLease = new(1, 1);

    public DouyinCommentService(
        IDouyinCommentSource source,
        DouyinCommentOptions options,
        IWriteGate gate,
        ILogger logger,
        IOwnerLookup? owner = null)
        : this(source, () => options, gate, logger, owner)
    {
    }

    /// <summary>
    /// 用运行期可热更新的配置（DI 走这个）：每次都读 <see cref="DouyinOptionsService.Current"/> 的评论段。
    /// </summary>
    public DouyinCommentService(
        IDouyinCommentSource source,
        DouyinOptionsService optionsService,
        IWriteGate gate,
        ILogger logger,
        IOwnerLookup? owner = null)
        : this(source, () => optionsService.Current.Comment, gate, logger, owner)
    {
        ArgumentNullException.ThrowIfNull(optionsService);
    }

    private DouyinCommentService(
        IDouyinCommentSource source,
        Func<DouyinCommentOptions> optionsProvider,
        IWriteGate gate,
        ILogger logger,
        IOwnerLookup? owner)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(optionsProvider);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(logger);

        _source = source;
        _optionsProvider = optionsProvider;
        _gate = gate;
        _logger = logger;
        _owner = owner;
    }

    /// <inheritdoc />
    public bool CanRead => _optionsProvider().Enabled && _source.IsReady;

    /// <inheritdoc />
    public string UnavailableReason
    {
        get
        {
            if (!_optionsProvider().Enabled)
            {
                return "读评论没开（douyin.commentEnabled=false）。";
            }

            return _source.IsReady ? string.Empty : _source.NotReadyReason;
        }
    }

    /// <inheritdoc />
    public async Task<CommentPage> ListAsync(
        string itemId, int pages, int limit, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        if (!CanRead)
        {
            throw new InvalidOperationException(UnavailableReason);
        }

        var options = _optionsProvider();
        var maxPages = Math.Clamp(pages > 0 ? pages : options.MaxPages, 1, HardMaxPages);
        var maxComments = Math.Clamp(limit > 0 ? limit : options.MaxComments, 1, HardMaxComments);
        var timeoutMs = Math.Clamp(options.TimeoutSeconds, 5, 600) * 1000;

        var list = await _source
            .ListAsync(itemId, maxPages, maxComments, timeoutMs, ct)
            .ConfigureAwait(false);

        var (_, ownerName) = await ResolveOwnerAsync(ct).ConfigureAwait(false);

        // 能不能判「@主人」只看**昵称**：评论区里的提及是纯文本 `@某某`，
        // 只有名字能拿来比；只配了 uid 的部署照样判不出来（那就如实说判不出来）
        var canJudgeMentions = !string.IsNullOrWhiteSpace(ownerName);

        var comments = list.Comments
            .Select(comment => Map(comment, ownerName, canJudgeMentions))
            .ToList();

        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(list.Note))
        {
            notes.Add(list.Note);
        }

        if (list.Truncated)
        {
            notes.Add($"只回了前 {maxComments} 条（评论区还有更多）");
        }

        if (comments.Count == 0)
        {
            notes.Add("这条作品下没读到评论（也可能是评论区被关闭 / 加载失败）");
        }

        if (!canJudgeMentions)
        {
            notes.Add("没配抖音主人昵称，`@主人` 判断不可用（在「人员与名单」里配主人才判得出）");
        }

        return new CommentPage(
            ItemId: list.ItemId,
            Comments: comments,
            Pages: list.Pages,
            Truncated: list.Truncated || comments.Count >= maxComments,
            OwnerUnknown: !canJudgeMentions,
            Note: notes.Count == 0 ? null : string.Join('；', notes));
    }

    // ─────────────────────────── 写：回一条评论（G3 闸门） ───────────────────────────

    /// <inheritdoc />
    public bool CanReply => CanRead && _optionsProvider().WriteEnabled;

    /// <inheritdoc />
    public string ReplyUnavailableReason
    {
        get
        {
            var options = _optionsProvider();
            if (!options.Enabled)
            {
                return "读评论没开（douyin.commentEnabled=false）。";
            }

            if (!_source.IsReady)
            {
                return _source.NotReadyReason;
            }

            return options.WriteEnabled
                ? string.Empty
                : "回评论没开（douyin.commentWriteEnabled=false）：写回复默认关闭，打开后才受日配额约束。";
        }
    }

    /// <inheritdoc />
    public async Task<CommentReplyOutcome> ReplyAsync(
        CommentReplyRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _replyLease.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReplySerializedAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            _replyLease.Release();
        }
    }

    private async Task<CommentReplyOutcome> ReplySerializedAsync(
        CommentReplyRequest request, CancellationToken ct)
    {

        if (!request.HasLocator)
        {
            return CommentReplyOutcome.Failed(
                "要指定回复哪一条评论：必须给读评论返回的评论 id；作者 + 内容片段只用于辨认，不能替代 id。");
        }

        if (!CanReply)
        {
            return CommentReplyOutcome.Failed(ReplyUnavailableReason);
        }

        var text = (request.Text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return CommentReplyOutcome.Failed("回复正文是空的，没发。");
        }

        if (text.Length > MaxReplyChars)
        {
            // 截断一条**对外发言**是最糟的处理：话被砍一半比"没发"更容易得罪人
            return CommentReplyOutcome.Failed(
                $"回复太长（{text.Length} 字 > 上限 {MaxReplyChars} 字）：写短一点再发。");
        }

        var options = _optionsProvider();
        var quota = new WriteQuota(
            Action: ReplyAction,
            PerDay: options.ReplyPerDay,
            MinIntervalMs: Math.Max(0, options.ReplyIntervalSeconds) * 1000,
            OncePerTarget: options.ReplyOncePerTarget);

        var targetKey = TargetKeyOf(request);
        var now = DateTimeOffset.UtcNow;

        // 干跑**不占配额**：它没有任何对外动作。走闸门会让「先验一遍」把真回复的机会吃掉。
        if (!request.DryRun)
        {
            var decision = await _gate.CheckAsync(quota, targetKey, now, ct).ConfigureAwait(false);
            if (!decision.Allowed)
            {
                // 拒绝也要留痕：主人事后翻账，"没人试过"与"有人试了被拦"必须能区分
                await _gate.RecordAsync(
                        quota, targetKey, request.ItemId, request.CommentId,
                        ok: false, note: $"denied:{decision.Reason}", now, ct)
                    .ConfigureAwait(false);

                return CommentReplyOutcome.Refused(decision.Reason ?? "写闸门拒绝了这次回复。");
            }

            // 已在同一实例的写信号量内通过检查；在把请求交给进程外 sidecar 之前先占用目标与配额。
            // 之后即使结果帧丢失 / 超时，也无法确认是否已按回车，保守地禁止后续自动重审为可写。
            if (!await _gate.TryReserveAsync(
                    quota, targetKey, request.ItemId, request.CommentId, now, ct)
                .ConfigureAwait(false))
            {
                _logger.Error("回评论预留未落库，已中止派发：itemId={ItemId} 目标={Target}", request.ItemId, targetKey);
                return CommentReplyOutcome.Failed("写闸门预留未持久化，已取消派发，未提交评论。");
            }
        }

        var timeoutMs = Math.Clamp(options.TimeoutSeconds, 5, 600) * 1000;

        DouyinCommentReplyResult result;
        try
        {
            result = await _source
                .ReplyAsync(
                    new DouyinCommentReplyRequest(
                        ItemId: request.ItemId,
                        Text: text,
                        Commit: !request.DryRun,
                        CommentId: request.CommentId,
                        Author: request.Author,
                        TextMatch: request.TextMatch),
                    timeoutMs,
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!request.DryRun)
            {
                await _gate.RecordAsync(
                        quota, targetKey, request.ItemId, request.CommentId,
                        ok: true, note: "uncertain-transport:cancelled", DateTimeOffset.UtcNow, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            throw;
        }
        catch (DouyinCommentReplyRejectedException ex)
        {
            _logger.Warning("回评论明确未提交：itemId={ItemId} 目标={Target} 原因={Message}", request.ItemId, targetKey, ex.Message);
            if (!request.DryRun)
            {
                // 只有 sidecar 明确 ok:false 才能释放预留；释放失败时如实告知仍被锁定，不能宣称可重试。
                var released = await _gate.TryReleaseAsync(
                        quota, targetKey, request.ItemId, request.CommentId, ex.Message, DateTimeOffset.UtcNow, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!released)
                {
                    return CommentReplyOutcome.Failed(
                        $"{ex.Message}；但释放预留落库失败，同目标仍被锁定以防重复，请先人工核实。");
                }
            }
            return CommentReplyOutcome.Failed(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "回评论传输结果不确定：itemId={ItemId} 目标={Target}", request.ItemId, targetKey);

            if (!request.DryRun)
            {
                // 请求已派发但没拿到可解析的结果：可能已回车，按已提交消耗配额并继续锁定目标。
                await _gate.RecordAsync(
                        quota, targetKey, request.ItemId, request.CommentId,
                        ok: true, note: "uncertain-transport", DateTimeOffset.UtcNow, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return new CommentReplyOutcome(
                Ok: true, Error: null, Denied: false, DryRun: false, MatchedBy: null, Readback: false,
                Note: "提交响应丢失或超时，无法确认是否发出；已占用配额并锁定同一目标，请先人工核实、不要重发。",
                Uncertain: true);
        }

        if (!request.DryRun)
        {
            var note = result.Uncertain ? "uncertain-submit" : result.Readback ? "readback" : "submitted";
            await _gate.RecordAsync(
                    quota, targetKey, request.ItemId, request.CommentId,
                    ok: true, note: note, DateTimeOffset.UtcNow, CancellationToken.None)
                .ConfigureAwait(false);
        }

        _logger.Information(
            "回评论完成：itemId={ItemId} 目标={Target} 干跑={DryRun} 回读={Readback} 不确定={Uncertain}",
            request.ItemId, targetKey, result.DryRun, result.Readback, result.Uncertain);

        return new CommentReplyOutcome(
            Ok: true,
            Error: null,
            Denied: false,
            DryRun: result.DryRun,
            MatchedBy: result.MatchedBy,
            Readback: result.Readback,
            Note: result.Note,
            Uncertain: result.Uncertain);
    }

    /// <summary>
    /// 配额键：**评论 id 优先**（同一条评论只回一次）；没有评论 id 时才退回「视频 id + 作者」。
    /// </summary>
    /// <remarks>
    /// 2026-12-19 真机：旧口径是「作者优先」——同一主人不同评论/不同视频的 @，只要带了 author
    /// 就撞上旧的 `a:拉链` 记录被「同一目标已写过」误拦（不带 author 时又是 `c:…`，两种结果）。
    /// 现在以评论 id 为准；没有 id 时把作者限定在作品内，避免跨评论互相污染。
    /// </remarks>
    private static string TargetKeyOf(CommentReplyRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.CommentId))
        {
            return $"c:{request.CommentId.Trim()}";
        }

        if (!string.IsNullOrWhiteSpace(request.Author))
        {
            return $"a:{request.ItemId.Trim()}:{request.Author.Trim()}";
        }

        return "unknown";
    }


    /// <summary>把底座的一条评论映射成给模型看的形状（截断 + <c>@主人</c> 判定）。</summary>
    private static CommentItem Map(
        DouyinCommentItem comment, string? ownerName, bool canJudgeMentions)
    {
        var text = comment.Text ?? string.Empty;
        var truncated = text.Length > MaxCommentChars;
        if (truncated)
        {
            text = string.Concat(text.AsSpan(0, MaxCommentChars), "…");
        }

        // 判不了就给 null（= 不知道），不要给 false（= 确认没 @ 我）：两者会导致完全不同的行为
        bool? mentionsOwner = canJudgeMentions
            ? comment.Mentions.Any(mention =>
                mention.Trim().Contains(ownerName!.Trim(), StringComparison.Ordinal))
            : null;

        return new CommentItem(
            Id: comment.Id,
            Author: comment.Author,
            AuthorId: comment.AuthorId,
            Text: text,
            Time: comment.Time,
            Likes: comment.Likes,
            ReplyCount: comment.ReplyCount,
            Pinned: comment.Pinned,
            MentionsOwner: mentionsOwner,
            Mentions: comment.Mentions,
            TextTruncated: truncated);
    }

    /// <summary>
    /// 取抖音侧的主人（昵称用于 <c>@</c> 判定）。查不到就返回空对 —— **不抛**：
    /// 读评论不该因为"主人没配"整个失败，只是 <c>@主人</c> 这一列判不出来。
    /// </summary>
    private async Task<(string? OwnerId, string? OwnerName)> ResolveOwnerAsync(CancellationToken ct)
    {
        if (_owner is null)
        {
            return (null, null);
        }

        try
        {
            return await _owner.GetAsync(DouyinChannel.PlatformName, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "查抖音主人失败：这次读评论的 `@主人` 判定不可用");
            return (null, null);
        }
    }
}
