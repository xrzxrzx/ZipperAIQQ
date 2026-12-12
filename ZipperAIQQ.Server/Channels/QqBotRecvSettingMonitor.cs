using Microsoft.Extensions.Hosting;
using Serilog;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Alerts;
using ZipperAIQQ.Server.Identity;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Channels;

/// <summary>
/// 官方平台「群消息接收」巡检（迁移方案 Q-9 的运维口径）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>：群主在机器人资料页把「消息接收」从"全部"改成"仅 @我"之后，
/// 平台**不会再推</b>任何群消息 —— 服务端看到的现象是"这个群突然安静了"，
/// 而通道本身一切正常（连接在、发得出去）。这种"静默失聪"只能靠主动核对
/// <c>GET /v2/groups/{group_openid}/bot_state</c> 的 <c>recv_msg_setting</c> 发现。
/// </para>
/// <para>
/// <b>为什么不只看 <c>GROUP_MSG_RECEIVE/REJECT</c> 事件</b>：那两条是平台对**单条消息**的
/// 拒绝回执，只在"有人说话且被拒"时才来。没人说话的群永远不会有回执，
/// 于是"要么整月没消息、要么早就被关了"根本分不清。事件做即时告警，本服务做兜底核对，
/// 两条一起才闭环（这就是 Q-9 的结论）。
/// </para>
/// <para>
/// <b>三条运维口径（照要求写死，别顺手放宽）</b>：
/// </para>
/// <list type="number">
///   <item><b>只看放行清单里的群</b>（<c>access.qqbot.scopeGroups</c>）：清单外的群本来就不回，
///         它的接收设置与"我该不该管"无关 —— 逐个查只会白烧配额。</item>
///   <item><b>失败只记日志、不刷告警</b>：通道断开 / token 失效时每个群都会失败，
///         若逐个报出去就是一场告警风暴，而主人真正的动作是"等它连回来"。</item>
///   <item><b>同一个群同一状态只报一次</b>：状态变化才报。磁盘上那份记录会随进程重启清空
///         （重启后第一轮会重报一次已知的坏状态），这是刻意换来的简单 —— 重启本来就不频繁，
///         而"重启后忘记自己报过"比"漏报一个新坏掉的群"糟得多。</item>
/// </list>
/// <para>
/// <b>通道没启用就什么都不做</b>（<c>qq.driver != official</c>）：连一条查询都不发。
/// NapCat 期间这个服务是纯噪声，也不该去碰还在初始化中的官方通道。
/// </para>
/// </remarks>
public sealed class QqBotRecvSettingMonitor : BackgroundService
{
    /// <summary>「接收全部消息」的取值（实测返回 <c>all</c>）。</summary>
    public const string AllMessages = "all";

    /// <summary>默认巡检间隔。与 <see cref="ZipperAIQQ.Server.Contacts.OwnerScopeResolver"/> 的成功间隔同量级。</summary>
    /// <remarks>
    /// 10 分钟的理由：<c>bot_state</c> 是**群级配置**，人改它的频率是"偶尔"；
    /// 而每个群一次 HTTP 往返，清单大时（几十个群）节奏太快就变成自己给自己限流。
    /// </remarks>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(10);

    private readonly IRuntimeSettingsStore _settings;
    private readonly QqBotChannel? _qqbot;
    private readonly bool _useOfficialQq;
    private readonly IAlertSink? _alerts;
    private readonly ILogger _logger;
    private readonly TimeSpan _interval;

    /// <summary>每个群上一次看到的 <c>recv_msg_setting</c>（状态变化才报）。</summary>
    private readonly Dictionary<string, string?> _lastSeen = new(StringComparer.Ordinal);

    private readonly object _gate = new();

    /// <param name="settings">运行期设置（读放行清单）。</param>
    /// <param name="logger">日志（失败原因留在这里，不进用户可见文案）。</param>
    /// <param name="qqbot">官方通道；<c>null</c> = 该驱动没启用官方通道（napcat）。</param>
    /// <param name="useOfficialQq"><c>qq.driver</c> 是否指向官方平台（与 <c>QqBotChannel</c> 注册同源）。</param>
    /// <param name="alerts">告警出口（走既有 <see cref="IAlertSink"/>，不自己发消息）。</param>
    /// <param name="interval">巡检间隔；<c>null</c> 或非正数 = 用 <see cref="DefaultInterval"/>。</param>
    public QqBotRecvSettingMonitor(
        IRuntimeSettingsStore settings,
        ILogger logger,
        QqBotChannel? qqbot = null,
        bool useOfficialQq = false,
        IAlertSink? alerts = null,
        TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _logger = logger;
        _qqbot = qqbot;
        _useOfficialQq = useOfficialQq;
        _alerts = alerts;

        // 非正数一律回到默认：0 秒间隔会把平台日志刷成"每轮几十次 429"
        _interval = interval is { } span && span > TimeSpan.Zero ? span : DefaultInterval;
    }

    /// <summary>本次部署是否真的会去查（官方驱动 + 官方通道在位）。</summary>
    public bool IsEnabled => _useOfficialQq && _qqbot is not null;

    /// <summary>
    /// 巡检一轮：逐个查放行清单里的群，<c>recv_msg_setting != all</c> 的报一条告警。
    /// </summary>
    /// <remarks>
    /// 单独抽成公开方法是为了单测能**只跑一轮**（不必等 10 分钟、也不必启动宿主）。
    /// 它自己不抛业务异常：查不到只记日志，与后台循环的口径一致。
    /// </remarks>
    public async Task PollOnceAsync(CancellationToken ct = default)
    {
        // 双保险：即使有人直接调本方法，未启用的部署也一条查询都不发
        if (!IsEnabled)
        {
            return;
        }

        var groups = await AccessSettings
            .GetScopeGroupsAsync(_settings, AccessKeys.QqBotPlatform, ct)
            .ConfigureAwait(false);

        ForgetGroupsOutside(groups);

        foreach (var groupOpenId in groups)
        {
            ct.ThrowIfCancellationRequested();

            string? setting;
            try
            {
                var state = await _qqbot!
                    .GetBotStateAsync(groupOpenId, ct)
                    .ConfigureAwait(false);

                if (state is null)
                {
                    // 群可能已解散 / 机器人被移出。这是"查不到"，不是"设置被改"——
                    // 按口径只记日志，下一轮再看（真的退群了，主人会从别处发现）
                    _logger.Warning(
                        "全量接收巡检：查不到群 {GroupOpenId} 的 bot_state（群可能已解散或机器人已被移出），本轮跳过",
                        QqBotOwnerBinding.Mask(groupOpenId));
                    continue;
                }

                setting = state.RecvMsgSetting?.Trim();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 失败只记日志（要求 ②）：通道断时每个群都会失败，逐个报就是告警风暴
                _logger.Warning(
                    ex,
                    "全量接收巡检：查询群 {GroupOpenId} 的 bot_state 失败（本轮跳过，不告警）",
                    QqBotOwnerBinding.Mask(groupOpenId));
                continue;
            }

            await ReportAsync(groupOpenId, setting, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 比对「上次看到的状态」，只在**变化**时动作：变坏就告警，回到 <c>all</c> 就只记日志。
    /// </summary>
    /// <remarks>
    /// 记账**先于**投递：告警投递失败也认为"这个状态已经报过了"，
    /// 否则通道不通时每 10 分钟重试一次投递，与"失败不刷告警"的口径自相矛盾。
    /// </remarks>
    private async Task ReportAsync(string groupOpenId, string? setting, CancellationToken ct)
    {
        var isAll = string.Equals(setting, AllMessages, StringComparison.OrdinalIgnoreCase);

        bool changed;
        lock (_gate)
        {
            _lastSeen.TryGetValue(groupOpenId, out var previous);
            changed = !string.Equals(previous, setting, StringComparison.Ordinal);
            _lastSeen[groupOpenId] = setting;
        }

        if (!changed)
        {
            return;
        }

        if (isAll)
        {
            _logger.Information(
                "全量接收巡检：群 {GroupOpenId} 的接收设置已回到全量（recv_msg_setting={Setting}）",
                QqBotOwnerBinding.Mask(groupOpenId),
                setting);
            return;
        }

        var masked = QqBotOwnerBinding.Mask(groupOpenId) ?? "（未知群）";
        _logger.Warning(
            "全量接收巡检：群 {GroupOpenId} 不再是全量接收（recv_msg_setting={Setting}），该群的消息会收不全",
            masked,
            setting ?? "（空）");

        if (_alerts is null)
        {
            return;
        }

        var text =
            $"⚠️ 群 {masked} 的「机器人消息接收」不再是全量（recv_msg_setting={setting ?? "空"}），" +
            "该群的消息可能收不全。请在群设置 → 机器人资料页把「消息接收」改回「接收全部消息」。";

        try
        {
            await _alerts
                .RaiseAsync(
                    new AlertMessage(AlertKind.RecvSettingOff, QqBotChannel.PlatformName, text, BeijingTime.Now),
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "全量接收巡检：告警投递失败（该状态已记录，下一轮不重复报）");
        }
    }

    /// <summary>
    /// 清掉已不在放行清单里的群的记录。
    /// </summary>
    /// <remarks>
    /// 不清的后果：某个群被移出清单又放回来时，记录还在 —— 若它的状态一个字节都没变，
    /// 就会被当成"没有变化"而永远不再报。移出去本来就意味着"不再关心"，记录也该一起走。
    /// </remarks>
    private void ForgetGroupsOutside(IReadOnlyList<string> groups)
    {
        lock (_gate)
        {
            if (_lastSeen.Count == 0)
            {
                return;
            }

            var known = new HashSet<string>(groups, StringComparer.Ordinal);
            var stale = _lastSeen.Keys.Where(k => !known.Contains(k)).ToList();

            foreach (var key in stale)
            {
                _lastSeen.Remove(key);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsEnabled)
        {
            _logger.Debug(
                "全量接收巡检未启用（qq.driver 不是 official 或官方通道未接入）：一次查询都不发");
            return;
        }

        _logger.Information(
            "全量接收巡检启动：每 {Minutes} 分钟核对一次放行清单里的群（要求 recv_msg_setting={Setting}）",
            _interval.TotalMinutes,
            AllMessages);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // 连"读清单"都失败也只会到这里：只记日志，绝不刷告警
                _logger.Warning(ex, "全量接收巡检本轮失败（只记日志，不刷告警）");
            }

            try
            {
                await Task.Delay(_interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
