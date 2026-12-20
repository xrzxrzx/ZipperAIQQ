namespace ZipperAIQQ.Server.Channels;

/// <summary>
/// 抖音评论区（B5）的运行参数（<c>douyin</c> 配置节的 <c>comment*</c> 键）。
/// </summary>
/// <remarks>
/// <para>
/// 键名**摊平成两级**（<c>douyin.commentMaxPages</c>，不是 <c>douyin.comment.maxPages</c>）：
/// 加载器只支持「section → key」两级（同 B2-b / B3 / B4 的偏差记录）。
/// </para>
/// <para>
/// 这里是**唯一真相**：分几页、读几条、写配额都在服务端算，sidecar 只兜硬上限
/// （一次最多 10 页 / 100 条 / 90 秒）。
/// </para>
/// <para>
/// **写能力默认关**（方案 D-08 / Q-05）：读评论是只读动作，写回复是**代替主人对外发言** ——
/// 前者开箱可用，后者必须显式打开，且打开后还受 <c>WriteGate</c> 的日配额与间隔约束。
/// </para>
/// <para>
/// **通知驱动的两个开关也默认关**（BUG-07）：<see cref="NoticeEnabled"/>（记录 / 发布 @ 通知）与
/// <see cref="NoticeAutoReplyEnabled"/>（把 @ 投给 Agent）。理由同上：留别人的话、替主人回话，
/// 都是要主人点头的事。
/// </para>
/// </remarks>
public sealed record DouyinCommentOptions
{
    /// <summary>
    /// 是否把 <c>douyin_comments</c>（读评论）给模型（默认开）。
    /// </summary>
    /// <remarks>
    /// 关的是「工具存不存在」：底座连不上时工具本来就不会出现（<c>IsReady=false</c>）；
    /// 这个开关是给「底座能用但不想让它去翻评论区」的场合。
    /// </remarks>
    public bool Enabled { get; init; } = true;

    /// <summary>一次最多翻几页评论（默认 3，硬顶 10）。</summary>
    /// <remarks>
    /// 「页」= 一次向下滚动拿到的增量；抖音评论是懒加载 + 虚拟滚动，页数太大会把
    /// 共享的那个 Chromium 标签页顶到 OOM，而评论区本身也不值得读那么深。
    /// </remarks>
    public int MaxPages { get; init; } = 3;

    /// <summary>一次最多回几条评论（默认 30，硬顶 100）。</summary>
    /// <remarks>每条评论都要进上下文；30 条已经够回答「大家在说什么」了。</remarks>
    public int MaxComments { get; init; } = 30;

    /// <summary>单次评论请求超时（秒，默认 180；客户端可改，5~600）。</summary>
    /// <remarks>
    /// <para>要导航到作品页 + 等懒加载 + 滚动分页，比普通查询慢得多，不能共用 <c>douyin.queryTimeoutMs</c>。</para>
    /// <para>
    /// 2026-12-19 真机：一次 <c>douyin_comment_reply</c> 在 <b>75000ms</b>（= 60s + 15s 宽限）被服务端掐断，
    /// sidecar 那边又过了 ~14 秒才走完「打开视频页 → 等评论区」（视频页 <c>domcontentloaded</c> 花了约 57 秒）。
    /// 60 秒对评论区这种要开页面 + 懒加载的动作太小了，默认提到 180 秒（服务端实际等 180+15=195 秒）。
    /// </para>
    /// </remarks>
    public int TimeoutSeconds { get; init; } = 180;

    /// <summary>
    /// 是否允许 <c>douyin_comment_reply</c>（默认**关**）。
    /// </summary>
    /// <remarks>
    /// 打开之后还要过 <c>WriteGate</c>（日配额 / 同人一次 / 间隔）：这个开关管的是
    /// 「这个能力存不存在」，闸门管的是「这一次准不准」。两道都要，因为它们的失效方式不同 ——
    /// 开关忘了关是"能力暴露"，闸门忘了配是"一把梭"。
    /// </remarks>
    public bool WriteEnabled { get; init; }

    /// <summary>@ 回复的日配额（默认 10）。</summary>
    /// <remarks>回复比顶层评论更容易被判定为「机器人」，配额砍半（方案 G3）。</remarks>
    public int ReplyPerDay { get; init; } = 10;

    /// <summary>两次回复之间的最小间隔（秒，默认 30）。</summary>
    public int ReplyIntervalSeconds { get; init; } = 30;

    /// <summary>同一个人只回一次（默认开）。</summary>
    /// <remarks>按「作者 id」计数；拿不到作者 id 时退化成「同一条评论只回一次」。</remarks>
    public bool ReplyOncePerTarget { get; init; } = true;

    // ── 通知驱动（BUG-07）：有人在评论区 @ 了我 ──

    /// <summary>
    /// 是否记录 / 发布「评论 @ 了我」通知（**默认关**：关着只打 debug）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么默认关：打开之后每一条 @ 都会进通知表、进通知流、上前端。
    /// 只跑私信的实例根本不需要它，而**通知里带的是别人的原话**（正文会被落库），
    /// 属于"要不要留这份数据"需要主人点头的事，不能升级时替他打开。
    /// </para>
    /// <para>
    /// 它只管「记录 / 发布」；要不要**回**是下面 <see cref="NoticeAutoReplyEnabled"/> 的事，
    /// 两个开关刻意分开：只记录不回复是最常见的用法。
    /// </para>
    /// </remarks>
    public bool NoticeEnabled { get; init; }

    /// <summary>
    /// 是否把「被 @」当成一条入站消息投给 Agent（**默认关**）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 打开后模型会看到一条带 <c>itemId</c> / <c>commentId</c> 的入站文本，
    /// 从而可以用现成的 <c>douyin_comment_reply</c> 去回 —— 这是"被 @ 就有响应"的最后一公里。
    /// </para>
    /// <para>
    /// ⚠️ **必须同时满足 <see cref="WriteEnabled"/> 才真的会回**：写能力是独立的一道闸门
    /// （<c>WriteGate</c> 的日配额 / 间隔 / 同人一次 / 24 小时窗口都在它后面）。
    /// 只开这个、不开 <see cref="WriteEnabled"/> ⇒ **只记录不回复**，并在日志里说清原因 ——
    /// 自动回评论是最容易被判定成机器人的动作（方案 D-08 / Q-05），默认值一个都不许动。
    /// </para>
    /// <para>
    /// 它依赖 <see cref="NoticeEnabled"/>：通知都不记录时，"把 @ 投给 Agent"没有来源。
    /// </para>
    /// </remarks>
    public bool NoticeAutoReplyEnabled { get; init; }
}
