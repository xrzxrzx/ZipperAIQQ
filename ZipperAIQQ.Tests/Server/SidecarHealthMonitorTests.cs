using Serilog;
using ZipperAIQQ.Server.Alerts;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Configuration;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// sidecar 看护（BUG-11：四态判据）：断开 / 静默 / 掉登录 / 页面崩，以及重启的开关与冷却。
/// </summary>
/// <remarks>
/// 三条纪律：① 不起任何进程（重启走假实现）；② 不用系统时钟（时间由用例给）；
/// ③ 断言"告警只发一次"，因为线上每 30 秒就会检查一次，重复告警等于刷屏。
/// </remarks>
public sealed class SidecarHealthMonitorTests
{
    private sealed class FakeLogin : IChannelLogin
    {
        public bool IsConnected { get; set; } = true;

        public string LoginState { get; set; } = DouyinLoginState.Online;

        public DouyinBrowserState? BrowserState { get; set; }

        public string? SelfId => null;

        public string? LoginMessage => null;

        public string? LoginQrBase64 => null;

        public DateTimeOffset? LoginQrAt => null;

        public string? Driver => null;

        public string? DriverRejectNote => null;

        public DouyinLoginChallenge? Challenge => null;

        public Task RequestLoginAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SubmitChallengeAsync(string kind, string value, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    /// <summary>活性口：静默时长可由用例直接摆（真实现里它是算出来的）。</summary>
    private sealed class FakeLiveness : ISidecarLiveness
    {
        public TimeSpan? Silent { get; set; } = TimeSpan.FromSeconds(10);

        public DateTimeOffset? LastFrame { get; set; } = DateTimeOffset.UtcNow;

        public TimeSpan? SilentFor => Silent;

        public DateTimeOffset? LastFrameAt => LastFrame;
    }

    /// <summary>假重启：只记账，**绝不真起进程**。</summary>
    private sealed class FakeRestarter : ISidecarRestarter
    {
        public List<string> Commands { get; } = [];

        public bool Result { get; init; } = true;

        public bool Restart(string command)
        {
            Commands.Add(command);
            return Result;
        }
    }

    private sealed class FakeAlerts : IAlertSink
    {
        public List<AlertMessage> Sent { get; } = [];

        public Task<bool> RaiseAsync(AlertMessage alert, CancellationToken ct = default)
        {
            Sent.Add(alert);
            return Task.FromResult(true);
        }
    }

    private sealed record Rig(
        SidecarHealthMonitor Monitor,
        FakeLogin Login,
        FakeLiveness Liveness,
        FakeAlerts Alerts,
        FakeRestarter Restarter);

    private static Rig Create(
        SidecarHealthOptions? options = null,
        bool withRestarter = true)
    {
        var login = new FakeLogin();
        var liveness = new FakeLiveness();
        var alerts = new FakeAlerts();
        var restarter = new FakeRestarter();
        var monitor = new SidecarHealthMonitor(
            login,
            alerts,
            new LoggerConfiguration().CreateLogger(),
            options ?? new SidecarHealthOptions(),
            withRestarter ? restarter : null,
            liveness);

        return new Rig(monitor, login, liveness, alerts, restarter);
    }

    // ─────────────────────────── ① WS 断开（原判据）───────────────────────────

    [Fact]
    public void Disconnect_below_threshold_does_not_alert()
    {
        var rig = Create();
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.IsConnected = false;
        rig.Monitor.CheckOnce(t0);
        rig.Monitor.CheckOnce(t0.AddMinutes(2));

        Assert.Empty(rig.Alerts.Sent);
    }

    [Fact]
    public void Disconnect_past_threshold_alerts_once_and_is_throttled()
    {
        var rig = Create();
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.IsConnected = false;
        rig.Monitor.CheckOnce(t0);
        rig.Monitor.CheckOnce(t0.AddMinutes(4));

        Assert.Single(rig.Alerts.Sent);

        rig.Monitor.CheckOnce(t0.AddMinutes(5));
        Assert.Single(rig.Alerts.Sent);
    }

    [Fact]
    public void Reconnect_resets_state()
    {
        var rig = Create();
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.IsConnected = false;
        rig.Monitor.CheckOnce(t0);
        rig.Monitor.CheckOnce(t0.AddMinutes(4));
        Assert.Single(rig.Alerts.Sent);

        rig.Login.IsConnected = true;
        rig.Monitor.CheckOnce(t0.AddMinutes(5));

        rig.Login.IsConnected = false;
        rig.Monitor.CheckOnce(t0.AddMinutes(20));
        rig.Monitor.CheckOnce(t0.AddMinutes(24));

        // 超过节流窗口（10 分钟）后允许再次告警
        Assert.Equal(2, rig.Alerts.Sent.Count);
    }

    // ─────────────────────────── ② WS 在但静默 ───────────────────────────

    [Fact]
    public void Silent_past_threshold_alerts_once_with_facts()
    {
        var rig = Create();
        var t0 = DateTimeOffset.UtcNow;

        // WS 活着、登录态也正常 —— 只有"很久没收到帧"这一条坏
        rig.Login.IsConnected = true;
        rig.Liveness.Silent = TimeSpan.FromMinutes(6);
        rig.Liveness.LastFrame = t0.AddMinutes(-6);

        rig.Monitor.CheckOnce(t0);
        Assert.Single(rig.Alerts.Sent);

        // 每 30 秒巡检一次：同一态不许重复刷
        rig.Monitor.CheckOnce(t0.AddSeconds(30));
        rig.Monitor.CheckOnce(t0.AddMinutes(2));
        Assert.Single(rig.Alerts.Sent);

        var text = rig.Alerts.Sent[0].Text;
        Assert.Contains("静默", text);
        Assert.Contains("最后帧", text);
        Assert.Contains("登录态", text);
        Assert.Contains("自动重启", text);
    }

    [Fact]
    public void Silent_below_threshold_does_not_alert()
    {
        var rig = Create();
        var t0 = DateTimeOffset.UtcNow;

        rig.Liveness.Silent = TimeSpan.FromMinutes(4); // 阈值 5 分钟
        rig.Monitor.CheckOnce(t0);
        rig.Monitor.CheckOnce(t0.AddMinutes(1));

        Assert.Empty(rig.Alerts.Sent);
    }

    // ─────────────────────────── ③ 掉登录 ───────────────────────────

    [Fact]
    public void LoggedOut_alerts_after_grace()
    {
        var rig = Create();
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.LoginState = DouyinLoginState.LoggedOut;

        // 刚掉登录先给阈值（3 分钟）的宽限：可能是用户正在重新扫码
        rig.Monitor.CheckOnce(t0);
        Assert.Empty(rig.Alerts.Sent);

        rig.Monitor.CheckOnce(t0.AddMinutes(4));
        Assert.Single(rig.Alerts.Sent);
        Assert.Contains("loggedOut", rig.Alerts.Sent[0].Text);
    }

    // ─────────────────────────── ④ sidecar 自报页面崩了 ───────────────────────────

    [Fact]
    public void PageCrashed_alerts_immediately()
    {
        var rig = Create();
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.BrowserState = new DouyinBrowserState("crashed", 128, "页面崩溃", "page crash");

        // 页面崩是 sidecar 亲口报的准信，不再叠宽限
        rig.Monitor.CheckOnce(t0);

        Assert.Single(rig.Alerts.Sent);
        Assert.Contains("crashed", rig.Alerts.Sent[0].Text);
    }

    // ─────────────────────────── 重启：开关 / 冷却 ───────────────────────────

    [Fact]
    public void Restart_without_command_only_alerts()
    {
        // 没配命令（也没显式开关）= 只告警、不动手。
        // 注意别让机器上真实的 ZIPPER_SIDECAR_RESTART_CMD 影响这条用例。
        var previous = Environment.GetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD");
        Environment.SetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD", null);
        try
        {
            var rig = Create(withRestarter: true);
            var t0 = DateTimeOffset.UtcNow;

            rig.Login.BrowserState = new DouyinBrowserState("crashed", 128, "页面崩溃", "page crash");

            rig.Monitor.CheckOnce(t0);

            Assert.Single(rig.Alerts.Sent);
            Assert.Empty(rig.Restarter.Commands);            // 没命令：哪怕给了重启实现也不动手
            Assert.False(rig.Monitor.RestartAllowed);
            Assert.Contains("关闭", rig.Alerts.Sent[0].Text);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD", previous);
        }
    }

    [Fact]
    public void Restart_follows_command_when_switch_not_configured()
    {
        // BUG-11 上线当天的回归锁：旧版只看"有没有命令"，生产 run.cmd 里一直配着
        // ZIPPER_SIDECAR_RESTART_CMD。开关**没显式配置**时必须跟随命令可用性，
        // 否则一次发布就静默关掉了本来在工作的自愈。
        var rig = Create(new SidecarHealthOptions
        {
            RestartCommand = "schtasks /end /tn X & schtasks /run /tn X",
            RestartCooldownSeconds = 600,
        });
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.BrowserState = new DouyinBrowserState("crashed", 128, "页面崩溃", "page crash");

        rig.Monitor.CheckOnce(t0);

        Assert.Single(rig.Alerts.Sent);
        Assert.True(rig.Monitor.RestartAllowed);
        Assert.Single(rig.Restarter.Commands);           // 没写开关 = 有命令就动手
    }

    [Fact]
    public void Restart_explicit_false_wins_over_command()
    {
        // 显式关掉是允许的：那是有意为之，不是"默认值撞出来的"。
        var rig = Create(new SidecarHealthOptions
        {
            RestartEnabled = false,
            RestartCommand = "schtasks /end /tn X & schtasks /run /tn X",
        }, withRestarter: true);
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.BrowserState = new DouyinBrowserState("crashed", 128, "页面崩溃", "page crash");

        rig.Monitor.CheckOnce(t0);

        Assert.Single(rig.Alerts.Sent);
        Assert.False(rig.Monitor.RestartAllowed);
        Assert.Empty(rig.Restarter.Commands);
    }

    [Fact]
    public void Restart_enabled_calls_restarter_once_and_respects_cooldown()
    {
        var rig = Create(new SidecarHealthOptions
        {
            RestartEnabled = true,
            RestartCommand = "schtasks /end /tn X & schtasks /run /tn X",
            RestartCooldownSeconds = 600,
        });
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.BrowserState = new DouyinBrowserState("closed", 0, "已停止", "page closed");

        rig.Monitor.CheckOnce(t0);
        Assert.Single(rig.Restarter.Commands);
        Assert.Contains("已触发", rig.Alerts.Sent[0].Text);

        // 冷却内重复命中：既不重启（冷却），也不再告警（节流）
        rig.Monitor.CheckOnce(t0.AddMinutes(5));
        Assert.Single(rig.Restarter.Commands);
        Assert.Single(rig.Alerts.Sent);

        // 过了节流窗口与冷却：允许再来一次
        rig.Monitor.CheckOnce(t0.AddMinutes(11));
        Assert.Equal(2, rig.Restarter.Commands.Count);
    }

    [Fact]
    public void Restart_without_restarter_impl_reports_and_does_not_start_anything()
    {
        // 没注入重启实现（单测默认形态）：只告警，文案说明原因
        var rig = Create(
            new SidecarHealthOptions { RestartEnabled = true, RestartCommand = "echo nope" },
            withRestarter: false);
        var t0 = DateTimeOffset.UtcNow;

        rig.Login.BrowserState = new DouyinBrowserState("crashed", 64, "页面崩溃", "page crash");

        rig.Monitor.CheckOnce(t0);

        Assert.Single(rig.Alerts.Sent);
        Assert.Contains("没有可用的重启实现", rig.Alerts.Sent[0].Text);
        Assert.Empty(rig.Restarter.Commands);
    }

    [Fact]
    public void Restart_command_falls_back_to_environment_variable()
    {
        var previous = Environment.GetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD");
        try
        {
            Environment.SetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD", "schtasks /run /tn legacy");

            var monitor = new SidecarHealthMonitor(
                new FakeLogin(),
                new FakeAlerts(),
                new LoggerConfiguration().CreateLogger(),
                new SidecarHealthOptions { RestartEnabled = true });

            // 配置没写命令时回落到环境变量（老部署的行为不变）
            Assert.Equal("schtasks /run /tn legacy", monitor.RestartCommand);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD", previous);
        }
    }

    [Fact]
    public void Configuration_command_wins_over_environment_variable()
    {
        var previous = Environment.GetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD");
        try
        {
            Environment.SetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD", "env-cmd");

            var monitor = new SidecarHealthMonitor(
                new FakeLogin(),
                new FakeAlerts(),
                new LoggerConfiguration().CreateLogger(),
                new SidecarHealthOptions { RestartEnabled = true, RestartCommand = "yaml-cmd" });

            Assert.Equal("yaml-cmd", monitor.RestartCommand);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZIPPER_SIDECAR_RESTART_CMD", previous);
        }
    }
}
