using System.Text.Json.Nodes;
using ZipperAIQQ.Channel;

namespace ZipperAIQQ.Server.Channels;

/// <summary>
/// <c>/ws/channel</c> 的帧类型（设计 §3.2）。
/// </summary>
/// <remarks>
/// 方向是**不对称**的：<c>hello</c> / <c>inbound</c> / <c>ack</c> / <c>result</c> 由 sidecar 发来，
/// <c>outbound</c> / <c>query.*</c> / <c>ping</c> 由 Server 发出去。
/// </remarks>
public static class DouyinFrameTypes
{
    /// <summary>sidecar → Server：握手（版本、selfId、能力）。</summary>
    public const string Hello = "hello";

    /// <summary>sidecar → Server：一条入站消息。</summary>
    public const string Inbound = "inbound";

    /// <summary>Server → sidecar：一条出站消息（带 requestId）。</summary>
    public const string Outbound = "outbound";

    /// <summary>sidecar → Server：出站结果（requestId 配对）。</summary>
    public const string Ack = "ack";

    /// <summary>Server → sidecar：查询好友候选。</summary>
    public const string QueryContacts = "query.contacts";

    /// <summary>Server → sidecar：查询群候选。</summary>
    public const string QueryGroups = "query.groups";

    /// <summary>sidecar → Server：查询结果（requestId 配对）。</summary>
    public const string Result = "result";

    /// <summary>Server → sidecar：心跳（MVP 用 WS 层 ping，保留）。</summary>
    public const string Ping = "ping";

    /// <summary>sidecar → Server：心跳应答。</summary>
    public const string Pong = "pong";

    // ── 登录管理（2026-10-28：客户端可直接发起登录 / 退出）──

    /// <summary>Server → sidecar：开始登录（sidecar 走 douyin-im 登录流程并回传二维码）。</summary>
    public const string LoginStart = "login.start";

    /// <summary>Server → sidecar：退出抖音登录（只清登录态，sidecar 进程继续跑）。</summary>
    public const string LoginLogout = "login.logout";

    /// <summary>sidecar → Server：登录二维码（base64 PNG）。</summary>
    public const string LoginQr = "login.qr";

    /// <summary>sidecar → Server：登录状态变化（online / waitingQr / loggedOut / error）。</summary>
    public const string LoginState = "login.state";

    // ── 浏览器底座（2026-11-20 B1）：登录挑战与页面体征 ──

    /// <summary>sidecar → Server：登录需要人工介入（短信验证码 / 滑块）。</summary>
    public const string LoginChallenge = "login.challenge";

    /// <summary>Server → sidecar：用户回填的挑战答案。</summary>
    public const string LoginChallengeAnswer = "login.challenge.answer";

    /// <summary>sidecar → Server：浏览器页面体征（可用性 / 内存 / 上次动作）。</summary>
    public const string BrowserState = "browser.state";

    // ── 视频媒体（2026-11-26 B4）：详情 / 抽帧 / 抽音 ──

    /// <summary>Server → sidecar：取视频详情（时长 / 文案 / 播放地址）。</summary>
    public const string MediaVideo = "media.video";

    /// <summary>Server → sidecar：按时间点抽帧（回 JPEG base64）。</summary>
    public const string MediaFrames = "media.frames";

    /// <summary>Server → sidecar：取一段音频（回 16 kHz 单声道 WAV base64）。</summary>
    public const string MediaAudio = "media.audio";

    // ── 评论区（2026-11-26 B5）：读 / 回 ──

    /// <summary>Server → sidecar：读某条作品下的评论（分页由底座滚动完成）。</summary>
    public const string CommentList = "comment.list";

    /// <summary>Server → sidecar：回一条评论（<c>commit=false</c> 时只填入不提交）。</summary>
    public const string CommentReply = "comment.reply";

    // ── 评论区通知（BUG-07）：sidecar → Server ──

    /// <summary>
    /// sidecar → Server：有人在评论区 @ 了我 / 评论了我（<c>service=20003</c> 的互动消息）。
    /// </summary>
    /// <remarks>
    /// 为什么必须有这一帧：<c>service=20003</c> 的帧一直在到达 sidecar，但 B5 只做了**拉模式**
    /// （<c>comment.list</c> / <c>comment.reply</c> 要人先在私信里让它去读），
    /// 「被 @ 就进上下文」没有任何入口 —— 这就是 BUG-07「评论区 @ 机器人没响应」的根因。
    /// </remarks>
    public const string CommentNotice = "comment.notice";
}

/// <summary>抖音登录状态（字符串常量，进 JSON 也进 API 响应）。</summary>
public static class DouyinLoginState
{
    /// <summary>已登录且在线。</summary>
    public const string Online = "online";

    /// <summary>已发起登录，等用户扫码。</summary>
    public const string WaitingQr = "waitingQr";

    /// <summary>已退出登录（sidecar 可能还连着）。</summary>
    public const string LoggedOut = "loggedOut";

    /// <summary>登录过程出错（原因见 message）。</summary>
    public const string Error = "error";

    /// <summary>还没从 sidecar 收到过状态。</summary>
    public const string Unknown = "unknown";
}

/// <summary>登录二维码帧体（<c>login.qr</c>）。</summary>
/// <param name="QrCodeBase64">PNG 的 base64（无 data: 前缀）。</param>
public sealed record DouyinLoginQr(string QrCodeBase64);

/// <summary>登录挑战的两种形态（<c>login.challenge</c> 的 <c>kind</c>）。</summary>
public static class DouyinChallengeKind
{
    /// <summary>短信验证码：用户在客户端输入 6 位码。</summary>
    public const string Sms = "sms";

    /// <summary>滑块：用户给缺口水平偏移（px）。</summary>
    public const string Slider = "slider";

    /// <summary>是否认得（不认得的挑战**不假装能处理**，交回人工）。</summary>
    public static bool IsKnown(string? kind) =>
        string.Equals(kind, Sms, StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, Slider, StringComparison.OrdinalIgnoreCase);
}

/// <summary>登录挑战帧体（<c>login.challenge</c>）。</summary>
/// <param name="Kind">见 <see cref="DouyinChallengeKind"/>。</param>
/// <param name="Hint">给用户看的提示（如「输入手机收到的 6 位验证码」）。</param>
/// <param name="BgBase64">滑块背景图（PNG base64，可空）。</param>
/// <param name="PieceBase64">滑块拼图块（PNG base64，可空）。</param>
public sealed record DouyinLoginChallenge(
    string Kind,
    string? Hint,
    string? BgBase64,
    string? PieceBase64);

/// <summary>浏览器体征帧体（<c>browser.state</c>）。</summary>
/// <param name="Page"><c>ok</c> / <c>recycling</c> / <c>crashed</c> / <c>closed</c> / <c>unknown</c>。</param>
/// <param name="MemoryMb">渲染堆占用（MB）；0 = 未测到。</param>
/// <param name="LastAction">上一个动作（人话，便于对照日志）。</param>
/// <param name="Note">补充说明（回收 / 崩溃原因）。</param>
public sealed record DouyinBrowserState(string? Page, int MemoryMb, string? LastAction, string? Note);

/// <summary>登录状态帧体（<c>login.state</c>）。</summary>
/// <param name="State">见 <see cref="DouyinLoginState"/>。</param>
/// <param name="SelfId">登录成功后的 uid。</param>
/// <param name="Nickname">昵称（日志与界面用）。</param>
/// <param name="Message">出错原因 / 补充说明。</param>
public sealed record DouyinLoginStateFrame(string State, string? SelfId, string? Nickname, string? Message);

/// <summary>一帧 <c>/ws/channel</c> 消息：<c>{type, time, data}</c>（设计 §3.1）。</summary>
/// <param name="Type">帧类型，见 <see cref="DouyinFrameTypes"/>。</param>
/// <param name="Data">帧体；缺 <c>data</c> 时是空对象（不是 null，省掉调用方判空）。</param>
public sealed record DouyinFrame(string Type, JsonObject Data);

/// <summary>评论区通知帧体（<c>comment.notice</c>，BUG-07）。</summary>
/// <param name="CommentId">被 @ / 被评论的那条评论 id（回评论要靠它定位）。</param>
/// <param name="ItemId">作品 id（读 / 回评论区都要它）。</param>
/// <param name="Kind">
/// 语义：<c>at</c>（提到了你，<c>notice_type=45</c>）/ <c>comment</c>（评论了你，<c>31</c>）/
/// <c>other</c>（不认识的 notice_type，仍留档）。
/// </param>
/// <param name="Text">已剥掉 <c>&lt;b&gt;</c> 等标签的正文。</param>
/// <param name="FromUid">触发者 uid（是不是自己由上层按 selfId 判）。</param>
/// <param name="FromNickname">触发者昵称（sidecar 的 <c>title</c> 字段）。</param>
/// <param name="NoticeId">平台通知 id（<c>notice_id_str</c>，有则用于去重 / 排查）。</param>
public sealed record DouyinCommentNotice(
    string CommentId,
    string ItemId,
    string Kind,
    string Text,
    string? FromUid,
    string? FromNickname,
    string? NoticeId);

/// <summary>握手帧（<c>hello</c>）。</summary>
/// <param name="Version">sidecar 声明的协议版本。</param>
/// <param name="Platform">sidecar 声明的平台标识（应为 <c>douyin</c>）。</param>
/// <param name="SelfId">当前登录的抖音账号 uid；未登录时为 <c>null</c>。</param>
/// <param name="Capabilities">sidecar 支持的能力（<c>text</c> / <c>image</c> / <c>mention</c> / <c>reply</c>）。</param>
/// <param name="Driver">
/// 底座驱动（<c>im</c> / <c>web</c>）；老 sidecar 不带这个字段 → <c>null</c>（按 <c>im</c> 处理）。
/// </param>
public sealed record DouyinHello(
    string? Version,
    string? Platform,
    string? SelfId,
    IReadOnlyList<string> Capabilities,
    string? Driver = null);

/// <summary>出站结果帧（<c>ack</c>）。</summary>
/// <param name="RequestId">配对键；缺了就没法配对（会被丢弃）。</param>
/// <param name="Ok">是否成功。</param>
/// <param name="Error">失败原因（sidecar 给的原文，如 <c>conversation-risk</c> 拒绝）。</param>
/// <param name="Code">
/// 失败码（<c>auth</c> / <c>risk</c> / <c>not_found</c> / <c>timeout</c> / <c>readback</c> / <c>page</c> / <c>unknown</c>）。
/// 浏览器底座才有；老 sidecar 不带 → <c>null</c>。用于让日志与模型区分「该不该重试」。
/// </param>
/// <param name="Degraded">降级项（如 <c>reply_to</c>）：**发出去了但没原样还原**，必须让上层知道。</param>
public sealed record DouyinAck(
    string? RequestId,
    bool Ok,
    string? Error,
    string? Code = null,
    string? Degraded = null,
    string? Via = null,
    int? Status = null,
    int? Images = null);

/// <summary>查询结果帧（<c>result</c>）。</summary>
/// <param name="RequestId">配对键。</param>
/// <param name="Ok">是否成功。</param>
/// <param name="Error">失败原因。</param>
/// <param name="Contacts">好友候选（<c>query.contacts</c> 的结果）。</param>
/// <param name="Groups">群候选（<c>query.groups</c> 的结果）。</param>
public sealed record DouyinQueryResult(
    string? RequestId,
    bool Ok,
    string? Error,
    IReadOnlyList<ContactInfo> Contacts,
    IReadOnlyList<GroupInfo> Groups)
{
    /// <summary>
    /// 原始 <c>result</c> 帧的 data（媒体查询用：<c>video</c> / <c>frames</c> / <c>wav</c> 都在里面）。
    /// </summary>
    /// <remarks>
    /// 做成属性而不是构造参数：好友 / 群那两条路**不需要**它，多一个位置参数会让所有构造点
    /// 都得写一个恒为 <c>null</c> 的实参。解析仍然集中在 <see cref="DouyinProtocol"/>。
    /// </remarks>
    public JsonObject? Data { get; init; }
}
