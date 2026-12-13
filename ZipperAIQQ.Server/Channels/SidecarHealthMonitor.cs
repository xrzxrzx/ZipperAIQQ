using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Hosting;
using Serilog;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Server.Alerts;
using ZipperAIQQ.Server.Configuration;

namespace ZipperAIQQ.Server.Channels;

/// <summary>
/// 抖音 sidecar 健康看护（2026-11-11 故障后补，2026-12-13 BUG-11 扩成四态）。
/// </summary>
/// <remarks>
/// <para>
/// 通道看门狗只管「服务端能不能连上 sidecar」，管不到「sidecar 进程还活着但卡死」。
/// </para>
/// <para>
/// <b>为什么是四态</b>（BUG-11 真机证据）：约每 3 天一次 `page crash` → `context 意外关闭`，
/// 进程随后退出；而旧判据只有 <c>IsConnected</c>（<c>_connection is not null</c>），
/// 「WS 还在、页面订阅早死了」这种最常见的坏法**一条都报不出来**。现在任一命中即告警：
/// </para>
/// <list type="number">
///   <item>WS 断开（原判据）；</item>
///   <item>WS 在、但 <see cref="ISidecarLiveness.SilentFor"/> 超过阈值（页面 / 订阅死了）；</item>
///   <item><see cref="IChannelLogin.LoginState"/> 不是 <c>online</c>（掉登录）；</item>
///   <item>sidecar 自报页面状态是 <c>crashed</c> / <c>closed</c>。</item>
/// </list>
/// <para>
/// 重启命令**配置优先、环境变量兜底**（<see cref="SidecarHealthOptions.RestartCommand"/> →
/// <c>ZIPPER_SIDECAR_RESTART_CMD</c>），且默认**关**：动线上进程要先有人显式打开。
/// </para>
/// </remarks>
public sealed class SidecarHealthMonitor : BackgroundService
{
    private readonly IChannelLogin _douyin;
    private readonly IAlertSink _alerts;
    private readonly ILogger _logger;
    private readonly SidecarHealthOptions _options;
    private readonly ISidecarRestarter? _restarter;
    private readonly ISidecarLiveness? _liveness;
    private readonly TimeSpan _alertAfter;
    private readonly TimeSpan _silentAfter;
    private readonly TimeSpan _restartCooldown;
    private readonly string? _restartCommand;

    /// <summary>是否允许自动重启（显式开关优先，否则跟随"有没有重启命令"）。</summary>
    private readonly bool _restartAllowed;
    // 节流用「本次检查的时间」，而不是系统时钟 —— 否则测试与回放时判定不一致
    private DateTimeOffset _now;
    private readonly AlertThrottle _throttle;
    private DateTimeOffset? _downSince;
    private DateTimeOffset? _lastRestartAt;

    /// <param name="douyin">登录 / 页面体征的读口（<see cref="IChannelLogin"/>）。</param>
    /// <param name="alerts">告警出口。</param>
    /// <param name="logger">日志。</param>
    /// <param name="options">看护参数（阈值 / 开关 / 冷却）；<c>null</c> = 全用默认值。</param>
    /// <param name="restarter">
    /// 重启动作。**不传 = 不重启**（只告警）：单测里绝不真起进程，
    /// 生产由 DI 注入 <see cref="ProcessSidecarRestarter"/>。
    /// </param>
    /// <param name="liveness">
    /// 活性补充口（静默时长 / 最后帧时间）。<c>null</c> = 这一态判不了，
    /// 其余三态照常工作（老调用点不传也能跑）。
    /// </param>
    public SidecarHealthMonitor(
        IChannelLogin douyin,
        IAlertSink alerts,
        ILogger logger,
        SidecarHealthOptions? options = null,
        ISidecarRestarter? restarter = null,
        ISidecarLiveness? liveness = null)
    {
        ArgumentNullException.ThrowIfNull(douyin);
        ArgumentNullException.ThrowIfNull(alerts);
        ArgumentNullException.ThrowIfNull(logger);

        _douyin = douyin;
        _alerts = alerts;
        _logger = logger;
        _options = options ?? new SidecarHealthOptions();
        _restarter = restarter;
        _liveness = liveness;

        _alertAfter = TimeSpan.FromSeconds(Math.Max(1, _options.AlertAfterSeconds));
        _silentAfter = TimeSpan.FromSeconds(Math.Max(1, _options.SilentAlertSeconds));
        _restartCooldown = TimeSpan.FromSeconds(Math.Max(1, _options.RestartCooldownSeconds));

        // 配置优先、环境变量兜底（老部署只配了环境变量，行为不变）
        _restartCommand = string.IsNullOrWhiteSpace(_options.RestartCommand)
            ? Environment.GetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD")
            : _options.RestartCommand;

        // BUG-11 上线当天的回归：旧实现只看"有没有命令"，而生产 run.cmd 早就配了
        // ZIPPER_SIDECAR_RESTART_CMD，自动重启**一直在工作**。把开关默认成 false 的话，
        // 一次发布就会把它静默关掉。所以没显式配置时，跟随"命令是否可用"。
        _restartAllowed = _options.RestartEnabled ?? !string.IsNullOrWhiteSpace(_restartCommand);

        _throttle = new AlertThrottle(TimeSpan.FromMinutes(10), () => _now);
    }

    /// <summary>当前生效的重启命令（<c>null</c> = 没配，只告警）。</summary>
    public string? RestartCommand => _restartCommand;

    /// <summary>当前是否允许自动重启（显式开关优先，否则跟随命令是否可用）。</summary>
    public bool RestartAllowed => _restartAllowed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.Information(
            "sidecar 健康看护启动：断开 {Minutes} 分钟告警；WS 在但静默 {Silent} 分钟告警；自动重启 {Restart}",
            _alertAfter.TotalMinutes,
            _silentAfter.TotalMinutes,
            DescribeRestartState());

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                CheckOnce(DateTimeOffset.UtcNow);
                await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "sidecar 健康检查失败（下一轮继续）");
            }
        }
    }

    /// <summary>单次检查（拆出来便于测试）。</summary>
    public void CheckOnce(DateTimeOffset now)
    {
        _now = now;

        var problem = Describe();
        if (problem is null)
        {
            if (_downSince is not null)
            {
                _logger.Information("sidecar 已恢复（异常持续 {Seconds:F0} 秒）",
                    (now - _downSince.Value).TotalSeconds);
            }

            _downSince = null;
            return;
        }

        _downSince ??= now;
        var lasting = now - _downSince.Value;

        // 断开 / 掉登录要等满阈值（可能是 sidecar 正在重启、或者用户正在扫码）；
        // 静默与「页面已崩」不叠等待：前者阈值本身就是 5 分钟的宽限，后者是 sidecar 亲口报的准信。
        if (problem.NeedsGrace && lasting < _alertAfter)
        {
            return;
        }

        var willRestart = CanRestart(now, out var restartNote);

        if (_throttle.TryAcquire($"sidecar:{problem.Kind}"))
        {
            var text = $"{problem.Text}（{Facts()}；自动重启：{restartNote}）";
            _logger.Error("sidecar 看护告警：{Kind}（已持续 {Minutes:F0} 分钟）：{Text}",
                problem.Kind, lasting.TotalMinutes, text);

            _ = _alerts.RaiseAsync(
                new AlertMessage(AlertKind.ChannelDown, "douyin", $"⚠️ {text}", BeijingTime.Now),
                CancellationToken.None);
        }

        if (willRestart)
        {
            Restart(now);
        }
    }

    /// <summary>
    /// 判断现在坏在哪一态；四态全正常返回 <c>null</c>。
    /// </summary>
    /// <remarks>顺序即优先级：断开 &gt; 静默 &gt; 掉登录 &gt; 页面崩（后面的在"前面没坏"时才有意义）。</remarks>
    private SidecarProblem? Describe()
    {
        if (!_douyin.IsConnected)
        {
            return new SidecarProblem(
                SidecarProblemKind.Disconnected,
                true,
                "抖音 sidecar 已断开（WS 不在：进程挂了 / 正在重连）");
        }

        // ② WS 在、但很久没有入站帧 —— 浏览器崩了、页面还在但订阅掉了，都是这个样子
        if (_liveness?.SilentFor is { } silent && silent >= _silentAfter)
        {
            return new SidecarProblem(
                SidecarProblemKind.Silent,
                false,
                $"抖音 sidecar 连着但已静默 {silent.TotalMinutes:F1} 分钟"
                + $"（阈值 {_silentAfter.TotalMinutes:F0} 分钟：浏览器页面多半崩了 / 订阅掉了）");
        }

        // ③ 登录态丢了（cookie 过期 / 扫码态被清）
        if (!IsOnline(_douyin.LoginState))
        {
            return new SidecarProblem(
                SidecarProblemKind.NotLoggedIn,
                true,
                $"抖音登录态不是 online（当前 {_douyin.LoginState}）：需要重新登录");
        }

        // ④ sidecar 自报页面 crashed / closed（最直接的证据，来了就报）
        if (_douyin.BrowserState?.Page is { Length: > 0 } page && IsBrokenPage(page))
        {
            return new SidecarProblem(
                SidecarProblemKind.PageBroken,
                false,
                $"抖音浏览器页面状态为 {page}（sidecar 自报）：页面崩了 / 已关闭");
        }

        return null;
    }

    /// <summary>
    /// 告警文案里的可核对事实：静默时长、最后帧时间、登录态（BUG-11 要求"一眼看出是哪一态"）。
    /// </summary>
    private string Facts()
    {
        var silent = _liveness?.SilentFor;
        var last = _liveness?.LastFrameAt;

        var silentText = silent is null
            ? "静默未知（没收到过帧 / 无活性口）"
            : $"已静默 {silent.Value.TotalMinutes:F1} 分钟";

        // 时间一律 UTC + 后缀 Z：和服务端日志 / sidecar 日志对时间时不会差 8 小时
        var lastText = last is null
            ? "从未收到"
            : last.Value.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "Z";

        return $"{silentText}，最后帧 {lastText}，登录态 {_douyin.LoginState}";
    }

    private bool CanRestart(DateTimeOffset now, out string note)
    {
        if (!_restartAllowed)
        {
            note = "关闭（显式配了 channel.sidecarRestartEnabled=false）";
            return false;
        }

        if (string.IsNullOrWhiteSpace(_restartCommand))
        {
            note = "未配置重启命令";
            return false;
        }

        if (_restarter is null)
        {
            note = "没有可用的重启实现";
            return false;
        }

        if (_lastRestartAt is { } last && now - last < _restartCooldown)
        {
            var wait = _restartCooldown - (now - last);
            note = $"冷却中（还需 {wait.TotalMinutes:F0} 分钟）";
            return false;
        }

        note = "已触发";
        return true;
    }

    private void Restart(DateTimeOffset now)
    {
        if (_restarter is null || string.IsNullOrWhiteSpace(_restartCommand))
        {
            return;
        }

        _lastRestartAt = now;
        _logger.Error("尝试重启 sidecar：{Command}", _restartCommand);

        try
        {
            if (!_restarter.Restart(_restartCommand))
            {
                _logger.Error("sidecar 重启命令没能拉起（{Minutes} 分钟内不再重试）",
                    _restartCooldown.TotalMinutes);
            }
        }
        catch (Exception ex)
        {
            // 重启实现按契约不该抛；抄底一层，别让看护循环因为一次重启尝试而停摆
            _logger.Error(ex, "执行 sidecar 重启命令时抛异常（已忽略，下一轮继续）");
        }
    }

    private string DescribeRestartState()
    {
        if (!_restartAllowed)
        {
            return "关闭（显式配了 channel.sidecarRestartEnabled=false）";
        }

        return string.IsNullOrWhiteSpace(_restartCommand)
            ? "开启但没配重启命令（只告警）"
            : $"开启（冷却 {_restartCooldown.TotalMinutes:F0} 分钟）";
    }

    private static bool IsOnline(string state) =>
        string.Equals(state, DouyinLoginState.Online, StringComparison.OrdinalIgnoreCase);

    private static bool IsBrokenPage(string page) =>
        string.Equals(page, "crashed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(page, "closed", StringComparison.OrdinalIgnoreCase);

    /// <summary>四态里的「哪一态」——节流键与日志都按它区分。</summary>
    private enum SidecarProblemKind
    {
        Disconnected,
        Silent,
        NotLoggedIn,
        PageBroken,
    }

    /// <summary>一态异常的描述（文案 + 要不要等满阈值）。</summary>
    private sealed record SidecarProblem(
        SidecarProblemKind Kind,
        bool NeedsGrace,
        string Text);
}

/// <summary>
/// sidecar 的活性补充口：光看「WS 在不在」不够，还要知道「最近一次真的收到帧是什么时候」。
/// </summary>
/// <remarks>
/// 为什么不并进 <see cref="IChannelLogin"/>：那个接口是给 API / 客户端用的登录视图，
/// 塞进"静默时长"会让每个实现都得编一个没有意义的值（假实现返回 0 反而危险）。
/// 由 <see cref="DouyinChannel"/> 实现，DI 单独注册。
/// </remarks>
public interface ISidecarLiveness
{
    /// <summary>最近一次收到 sidecar 帧的时刻（UTC）；从没收到过为 <c>null</c>。</summary>
    DateTimeOffset? LastFrameAt { get; }

    /// <summary>已经多久没收到 sidecar 的帧（**不含**链路心跳）；没连过为 <c>null</c>。</summary>
    TimeSpan? SilentFor { get; }
}

/// <summary>
/// 「重启 sidecar 进程」这个动作的接缝。
/// </summary>
/// <remarks>
/// 抽成接口的唯一理由：单测里**绝不真起进程**（编码规范 §13 / 测试纪律）。
/// 真实实现见 <see cref="ProcessSidecarRestarter"/>，生产由 DI 注入。
/// </remarks>
public interface ISidecarRestarter
{
    /// <summary>
    /// 执行一次重启。**实现不许抛**（失败自己记日志并返回 <c>false</c>），
    /// 看护循环不该因为一次重启失败而停摆。
    /// </summary>
    /// <param name="command">重启命令（由 <see cref="SidecarHealthOptions.RestartCommand"/> 或环境变量给出）。</param>
    /// <returns>是否真的把命令拉起来了。</returns>
    bool Restart(string command);
}

/// <summary>
/// 用 <c>cmd.exe /c</c> 跑重启命令（Windows）。
/// </summary>
/// <remarks>
/// 与既有实现同口径：走 <c>cmd</c> 才能让部署脚本里那种
/// 「<c>schtasks /end ... &amp; schtasks /run ...</c>」的多条命令成立。
/// 放在同一文件是为了不新增 <c>Channels/</c> 下的文件（本轮改动只允许动已声明的文件）。
/// </remarks>
public sealed class ProcessSidecarRestarter : ISidecarRestarter
{
    private readonly ILogger _logger;

    public ProcessSidecarRestarter(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public bool Restart(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            _logger.Error("sidecar 重启命令为空，跳过");
            return false;
        }

        // 平台判据放在**实现**里而不是看护逻辑里：这样"能不能重启"由平台决定，
        // 服务端本体保持跨平台；也免得单测在 Linux 上因为一条 OS 判断而红。
        if (!OperatingSystem.IsWindows())
        {
            _logger.Warning("已配置 sidecar 重启命令，但当前不是 Windows，跳过（请外部守护）");
            return false;
        }

        try
        {
            // using：句柄立刻释放；进程本身是 cmd 的孙子，不会被 Dispose 带走。
            // 写全 System.Diagnostics.：本命名空间下还有个 ZipperAIQQ.Server.Process，
            // 裸写 Process 会被解析到那个命名空间（CS0234）。
            using var process = System.Diagnostics.Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + command,
                CreateNoWindow = true,
                UseShellExecute = false,
            });

            if (process is null)
            {
                _logger.Error("sidecar 重启命令没有启动起来（Process.Start 返回 null）");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "启动 sidecar 重启命令失败");
            return false;
        }
    }
}
