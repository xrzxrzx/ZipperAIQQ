using Serilog;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.QqBot;

namespace ZipperAIQQ.Server.Channels;

/// <summary>
/// 这次发送算「被动回复」还是「主动消息」。
/// </summary>
/// <remarks>
/// 官方平台把两条路**分成两套账**（迁移方案 G4）：被动回复只计次数，主动消息还要过
/// 「允许机器人主动发言」这道开关。「这一条到底走哪套账」在本仓库里由
/// <see cref="QqBotChannel"/> 内部判断（它记着每个会话的 <c>msg_id</c> 窗口），
/// 所以调用方**必须自己说清楚意图** —— 猜不出来，也不该去猜。
/// </remarks>
public enum SendSemantics
{
    /// <summary>被动回复：本轮有入站消息的 <c>msg_id</c>。平台不看主动消息开关。</summary>
    PassiveReply = 0,

    /// <summary>主动消息：没有 <c>msg_id</c>（定时任务 / 告警 / 汇总 / 代发）。要过主动消息开关。</summary>
    Proactive = 1,
}

/// <summary>一次主动消息预检的结论。</summary>
/// <remarks>
/// <see cref="Reason"/> 是**能直接给人看的中文原因**（客户端失败详情 / 告警正文 / 外部 WS 的 ack），
/// 不是给开发看的堆栈 —— 验收 A-16 要求"写明是授权问题，不是未知错误"。
/// </remarks>
public sealed record ProactiveSendCheck(bool Allowed, string? Reason)
{
    /// <summary>放行（含「这个平台根本没有这道闸」的情形）。</summary>
    public static readonly ProactiveSendCheck Ok = new(true, null);

    /// <summary>拦下：<paramref name="reason"/> 会原样透给发起方。</summary>
    public static ProactiveSendCheck Blocked(string reason) => new(false, reason);
}

/// <summary>
/// 主动消息的**发送前开关预检**（B4 的核心）。
/// </summary>
/// <remarks>
/// <para>
/// 官方平台的主动消息要过两道开关：群 → <c>GET /v2/groups/{gid}/bot_state</c> 的
/// <c>allow_proactive_msg</c>（群主开）；单聊 → <c>GET /v2/users/{openid}/info</c> 的
/// <c>allow_proactive_msg</c>（用户开）。两道都实测 200 可用（B0 执行手册 §3.5）。
/// </para>
/// <para>
/// 有这个预检，「没权限」就从**事后失败**（<c>40034105</c>）变成**事前可读原因**：
/// 定时任务不再白叫一次模型、告警能直接降级到下一个平台、汇总能说清为什么没转出去。
/// </para>
/// </remarks>
public interface IProactiveSendGuard
{
    /// <summary>
    /// 发之前问一句「这条主动消息会被平台拒吗」。
    /// </summary>
    /// <param name="chat">目标会话。</param>
    /// <param name="semantics">被动回复还是主动消息（见 <see cref="SendSemantics"/>）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>放行 / 拦下 + 可读原因。**不抛异常**：查不到也折成"拦下 + 原因"。</returns>
    Task<ProactiveSendCheck> CheckAsync(
        ChatRef chat,
        SendSemantics semantics,
        CancellationToken ct = default);
}

/// <summary>
/// <see cref="IProactiveSendGuard"/> 的实现：正式平台一律查开关，其余平台一律放行。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么只有 <c>qqbot</c> 有这一步</b>：NapCat（<c>qq</c>）与抖音（<c>douyin</c>）没有
/// 「主动消息开关」这个概念，硬加一步只会给既有路径多一个失败面（要求 5：既有行为不能变）。
/// </para>
/// <para>
/// <b>「查不到开关时发还是不发」——保守侧：不发。</b>四条理由：
/// </para>
/// <list type="number">
///   <item>
///     <b>盲发必然失败</b>：实测该群 <c>allow_proactive_msg=false</c>（B0 §3.5 现状提醒），
///     开关关着时盲发只会拿到 <c>40034105</c> —— 白花一次往返、白留一条"未知错误"。
///   </item>
///   <item>
///     <b>"失败原因可读"比"多试一次"值钱</b>：Q-4 已定「直接失败 + 可读原因，不延后重试」，
///     说明主人要的是**知道为什么没发**，而不是过一会儿莫名冒一句。
///   </item>
///   <item>
///     <b>失败面可自证</b>：查不到时返回的原因里带异常摘要，主人一看就知道是网络/鉴权问题，
///     而不是"机器人不理我"。反过来盲发成功了也不会有任何提示，出问题时更难查。
///   </item>
///   <item>
///     <b>代价可接受</b>：查不到开关只会发生在通道断开 / token 失效这种**本来就发不出去**的时刻，
///     盲发在这两种情况下同样是失败。
///   </item>
/// </list>
/// <para>
/// ⚠️ 已知代价（写清楚，免得以后当成 bug 查）：如果某个会话**刚**收到过消息（5 分钟被动窗口内），
/// <see cref="QqBotChannel"/> 会把这条主动消息当成被动回复发出去并成功；而本预检看不见那个窗口，
/// 于是**仍然会拦下**。这是刻意选择：一次"少发一条"比一次"过一会儿莫名冒一句"好收拾。
/// </para>
/// </remarks>
public sealed class QqBotProactiveSendGuard : IProactiveSendGuard
{
    /// <summary>会走预检的平台标识（与 <see cref="QqBotChannel.PlatformName"/> 同一个常量）。</summary>
    public const string Platform = QqBotChannel.PlatformName;

    private readonly QqBotChannel? _qqbot;
    private readonly ILogger _logger;

    /// <param name="qqbot">
    /// 官方通道；<c>null</c> = 该驱动没启用官方通道（<c>qq.driver=napcat</c>）。
    /// 用可空是为了让 <c>qq</c> / <c>douyin</c> 的部署**连一个空实现对象都不用多建**。
    /// </param>
    /// <param name="logger">日志（码值与原始异常留在这里，不进用户可见文案）。</param>
    public QqBotProactiveSendGuard(QqBotChannel? qqbot, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        _qqbot = qqbot;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ProactiveSendCheck> CheckAsync(
        ChatRef chat,
        SendSemantics semantics,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chat);

        // ① 被动回复（本轮有 msg_id）**不走预检**：官方对它没有"主动消息开关"这道闸，
        //    多查一次 = 多一次网络往返 + 多一个失败面（验收要求 ④）。
        if (semantics == SendSemantics.PassiveReply)
        {
            return ProactiveSendCheck.Ok;
        }

        // ② 只有官方平台有这道闸。qq（NapCat）/ douyin 一字不改（要求 5）。
        if (!string.Equals(chat.Platform, QqBotChannel.PlatformName, StringComparison.OrdinalIgnoreCase))
        {
            return ProactiveSendCheck.Ok;
        }

        // ③ 目标是官方平台、但官方通道没启用：这是部署问题，不是"没有开关"，必须说清楚。
        if (_qqbot is null)
        {
            return ProactiveSendCheck.Blocked(
                "QQ 官方通道没有启用（qq.driver 不是 official），这条主动消息发不出去");
        }

        try
        {
            return chat.Type == ChatType.Group
                ? await CheckGroupAsync(chat, ct).ConfigureAwait(false)
                : await CheckUserAsync(chat, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 停机是正常流程：交给调用方按 ct 处理，别记成"发送失败"
            throw;
        }
        catch (Exception ex)
        {
            // 查不到 = 网络 / token / 平台抖动。按保守口径**不发**（理由见类注释）。
            _logger.Warning(
                ex,
                "主动消息预检失败，按保守口径不发送（会话 {SessionId}）",
                chat.SessionId);

            return ProactiveSendCheck.Blocked(
                $"查询机器人主动消息开关失败（{ProactiveFailureText.Brief(ex)}），为免被平台拒绝，这条主动消息没有发送");
        }
    }

    /// <summary>群：查 <c>bot_state.allow_proactive_msg</c>（群主在机器人资料页开启）。</summary>
    private async Task<ProactiveSendCheck> CheckGroupAsync(ChatRef chat, CancellationToken ct)
    {
        var state = await _qqbot!.GetBotStateAsync(chat.Id, ct).ConfigureAwait(false);

        if (state is null)
        {
            _logger.Warning("主动消息预检：查不到群 {GroupOpenId} 的 bot_state", chat.Id);
            return ProactiveSendCheck.Blocked(
                $"查不到该群的机器人状态（{chat.SessionId}，群可能已解散或机器人已被移出），这条主动消息没有发送");
        }

        if (!state.AllowProactiveMsg)
        {
            _logger.Information(
                "主动消息预检：群 {GroupOpenId} 未允许机器人主动发言（member_role={Role}），拦下不发送",
                chat.Id,
                state.MemberRole ?? "未知");

            return ProactiveSendCheck.Blocked(
                "该群未允许机器人主动发言（群主可在机器人资料页开启「机器人主动发言」），这条主动消息没有发送");
        }

        return ProactiveSendCheck.Ok;
    }

    /// <summary>单聊：查 <c>users/{openid}/info.allow_proactive_msg</c>（用户自己开启）。</summary>
    private async Task<ProactiveSendCheck> CheckUserAsync(ChatRef chat, CancellationToken ct)
    {
        var info = await _qqbot!.GetUserInfoAsync(chat.Id, ct).ConfigureAwait(false);

        if (info is null)
        {
            _logger.Warning("主动消息预检：查不到用户 {UserOpenId} 的 info", chat.Id);
            return ProactiveSendCheck.Blocked(
                $"查不到该用户的机器人设置（{chat.SessionId}），这条主动消息没有发送");
        }

        if (!info.AllowProactiveMsg)
        {
            _logger.Information("主动消息预检：用户 {UserOpenId} 未允许主动推送，拦下不发送", chat.Id);
            return ProactiveSendCheck.Blocked(
                "该用户未允许主动推送（可在机器人资料页开启「允许主动推送」），这条主动消息没有发送");
        }

        return ProactiveSendCheck.Ok;
    }
}
