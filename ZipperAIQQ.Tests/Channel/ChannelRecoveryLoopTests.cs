using Serilog;
using Serilog.Core;
using Serilog.Events;
using ZipperAIQQ.Channel.Reliability;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 共用恢复循环：所有平台同一套「断开 → 退避 → 恢复」。
/// </summary>
/// <remarks>
/// 时钟与等待都是注入的 —— 测试不睡真实时间，也能断言「第几次等多久」。
/// </remarks>
public sealed class ChannelRecoveryLoopTests
{
    private const string RetryLogTemplate = "{Platform} 通道断开，第 {Attempt} 次重试将在 {Delay} 后";

    private sealed class ListSink : ILogEventSink
    {
        private readonly object _gate = new();
        private readonly List<LogEvent> _events = [];

        public void Emit(LogEvent logEvent)
        {
            lock (_gate)
            {
                _events.Add(logEvent);
            }
        }

        public IReadOnlyList<LogEvent> Snapshot()
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    private sealed class FakeChannel : IRecoverableChannel, IPlatformRequestedReconnect
    {
        public string Platform => "qq";

        public bool Connected { get; set; }

        /// <inheritdoc />
        public bool LastDisconnectWasPlatformRequested { get; set; }

        public int Attempts { get; private set; }

        /// <summary>第 n 次（1 起）尝试是否成功。</summary>
        public Func<int, bool> Recover { get; set; } = _ => false;

        public bool IsConnected => Connected;

        public Task<bool> TryRecoverAsync(CancellationToken ct)
        {
            Attempts++;
            Connected = Recover(Attempts);
            return Task.FromResult(Connected);
        }
    }

    private sealed class Harness
    {
        public FakeChannel Channel { get; } = new();
        public ChannelHealthMonitor Monitor { get; } = new("qq", openAfterFailures: 3, openCooldown: TimeSpan.FromSeconds(30));
        public List<TimeSpan> Delays { get; } = [];
        public List<ChannelAlert> Alerts { get; } = [];
        public DateTimeOffset Now { get; private set; } = new(2026, 11, 5, 12, 0, 0, TimeSpan.FromHours(8));
        public CancellationTokenSource Cts { get; } = new();
        public int CancelAfterDelays { get; set; } = 6;
        public ListSink Sink { get; } = new();

        public ChannelRecoveryLoop Loop => new(
            Channel,
            Monitor,
            new ReconnectPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)),
            new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.Sink(Sink)
                .CreateLogger())
        {
            PollInterval = TimeSpan.FromSeconds(5),
            Clock = () => Now,
            OnAlert = alert => Alerts.Add(alert),
            Delay = (delay, ct) =>
            {
                Delays.Add(delay);
                Now += delay;
                if (Delays.Count >= CancelAfterDelays)
                {
                    Cts.Cancel();
                }

                return Task.CompletedTask;
            },
        };
    }

    [Fact]
    public async Task Already_connected_does_not_try_to_recover()
    {
        var harness = new Harness();
        harness.Channel.Connected = true;
        harness.CancelAfterDelays = 1;

        await harness.Loop.RunAsync(harness.Cts.Token);

        Assert.Equal(0, harness.Channel.Attempts);
        Assert.Equal(CircuitState.Closed, harness.Monitor.State);
    }

    [Fact]
    public async Task Recovers_on_second_attempt_and_resets_the_counter()
    {
        var harness = new Harness();
        harness.Channel.Recover = attempt => attempt >= 2;
        harness.CancelAfterDelays = 3;

        await harness.Loop.RunAsync(harness.Cts.Token);

        Assert.Equal(2, harness.Channel.Attempts);
        Assert.True(harness.Channel.IsConnected);
        Assert.Equal(CircuitState.Closed, harness.Monitor.State);
        Assert.Equal(0, harness.Monitor.ConsecutiveFailures);
    }

    [Fact]
    public async Task Recovery_records_downtime_and_count()
    {
        var harness = new Harness();
        harness.Channel.Recover = attempt => attempt >= 2;
        harness.CancelAfterDelays = 3;

        await harness.Loop.RunAsync(harness.Cts.Token);

        Assert.Equal(1, harness.Monitor.DisconnectCount);
        Assert.NotNull(harness.Monitor.LastDowntime);
        Assert.True(harness.Monitor.LastDowntime > TimeSpan.Zero);
    }

    [Fact]
    public async Task Repeated_failures_back_off_then_open_the_circuit()
    {
        var harness = new Harness();
        harness.CancelAfterDelays = 4;

        await harness.Loop.RunAsync(harness.Cts.Token);

        // 1s → 2s → 4s（指数退避），第 3 次失败达到阈值后熔断
        Assert.Equal(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5)],
            harness.Delays);
        Assert.True(harness.Monitor.IsChannelDown);
        Assert.Equal(3, harness.Monitor.ConsecutiveFailures);
    }

    [Fact]
    public async Task Circuit_open_waits_for_cooldown_without_hammering()
    {
        var harness = new Harness();
        harness.CancelAfterDelays = 12;

        await harness.Loop.RunAsync(harness.Cts.Token);

        // 熔断后不再立刻重试：尝试次数应该被冷却期挡住，明显少于延迟次数
        Assert.True(harness.Channel.Attempts <= 5, $"实际尝试 {harness.Channel.Attempts} 次");
        Assert.True(harness.Monitor.IsChannelDown);
    }

    [Fact]
    public async Task Short_disconnect_logs_information_for_first_two_retries_then_warning()
    {
        var harness = new Harness();
        harness.CancelAfterDelays = 3;

        await harness.Loop.RunAsync(harness.Cts.Token);

        var events = harness.Sink.Snapshot();
        var retryLogs = events
            .Where(e => e.MessageTemplate.Text == RetryLogTemplate)
            .ToList();

        Assert.Equal(3, retryLogs.Count);
        Assert.Equal(
            [LogEventLevel.Information, LogEventLevel.Information, LogEventLevel.Warning],
            retryLogs.Select(e => e.Level).ToArray());

        // 熔断告警保持 Warning，不随短暂断开降噪一起降级。
        var breaker = Assert.Single(events, e =>
            e.MessageTemplate.Text == "{Platform} 通道连续失败达阈值，熔断 {Cooldown}（不再重试）");
        Assert.Equal(LogEventLevel.Warning, breaker.Level);
    }

    [Fact]
    public async Task Platform_requested_reconnect_skips_recovery_alert()
    {
        // 平台 op=7 轮换：0.5 秒就回来，不是故障 —— 不发「通道已恢复」告警给主人 QQ。
        var harness = new Harness();
        harness.Channel.LastDisconnectWasPlatformRequested = true;
        harness.Channel.Recover = attempt => attempt >= 1;
        harness.CancelAfterDelays = 2;

        await harness.Loop.RunAsync(harness.Cts.Token);

        Assert.True(harness.Channel.IsConnected);
        Assert.Empty(harness.Alerts);
    }

    [Fact]
    public async Task Unexpected_disconnect_still_raises_recovery_alert()
    {
        // 对照组：不是平台要求的断开（LastDisconnectWasPlatformRequested=false）→ 照旧告警。
        var harness = new Harness();
        harness.Channel.LastDisconnectWasPlatformRequested = false;
        harness.Channel.Recover = attempt => attempt >= 1;
        harness.CancelAfterDelays = 2;

        await harness.Loop.RunAsync(harness.Cts.Token);

        var alert = Assert.Single(harness.Alerts);
        Assert.False(alert.Opened);
        Assert.Equal("qq", alert.Platform);
    }
}
