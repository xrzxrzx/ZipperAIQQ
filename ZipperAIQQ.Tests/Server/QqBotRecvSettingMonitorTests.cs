using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Alerts;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Storage.Settings;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// Q-9 的运维口径：轮询 <c>bot_state.recv_msg_setting</c>，不是 <c>all</c> 就报一条告警。
/// </summary>
/// <remarks>
/// <para>
/// 四个必须守住的边界（每条都有对应用例）：
/// </para>
/// <list type="number">
///   <item><c>all</c> 时**一条告警都不报**（正常状态不该响）；</item>
///   <item>变成别的值时**报一次**，同一状态**不重复报**（10 分钟一条会把人逼疯）；</item>
///   <item>查询失败**只记日志不告警**（通道断时每个群都会失败，报出去就是告警风暴）；</item>
///   <item><c>qq.driver != official</c> 时**一次查询都不发**（不碰还没起来的通道）。</item>
/// </list>
/// <para>
/// 全部用假 API：不建连接、不取 token、不发网络请求。
/// </para>
/// </remarks>
public sealed class QqBotRecvSettingMonitorTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private const string GroupA = "5EBB48FD3EEE82FF41D10572BAA5258A";
    private const string GroupB = "11112222333344445555666677778888";

    private static QqBotOptions Options => new()
    {
        AppId = "app",
        AppSecret = "secret",
        WebSocketUrl = "wss://example.invalid/websocket",
    };

    [Fact]
    public async Task All_setting_reports_nothing()
    {
        var api = new FakeApi(("all", null));
        var alerts = new FakeAlertSink();
        var monitor = await NewMonitorAsync(api, alerts, useOfficialQq: true, GroupA);

        await monitor.PollOnceAsync();

        // 查过一遍（否则"没告警"可能只是"没查"），但一条告警都不该有
        Assert.Equal(1, api.BotStateCalls);
        Assert.Empty(alerts.Raised);
    }

    [Fact]
    public async Task A_changed_setting_alerts_once_and_does_not_repeat()
    {
        var api = new FakeApi(("all", null));
        var alerts = new FakeAlertSink();
        var monitor = await NewMonitorAsync(api, alerts, useOfficialQq: true, GroupA);

        await monitor.PollOnceAsync();       // 基线：all
        Assert.Empty(alerts.Raised);

        api.Set(GroupA, "at_me");            // 群主把它改成"仅 @我"
        await monitor.PollOnceAsync();

        var alert = Assert.Single(alerts.Raised);
        Assert.Equal(AlertKind.RecvSettingOff, alert.Kind);
        Assert.Equal(QqBotChannel.PlatformName, alert.Platform);
        Assert.Contains("不再是全量", alert.Text, StringComparison.Ordinal);
        // 告警正文里是打码值（openid 等同于这个平台的账号，不该在告警里明文满地跑）
        Assert.DoesNotContain(GroupA, alert.Text, StringComparison.Ordinal);

        // 同一个坏状态再查两轮：不再重复报
        await monitor.PollOnceAsync();
        await monitor.PollOnceAsync();
        Assert.Single(alerts.Raised);
    }

    [Fact]
    public async Task Recovering_to_all_then_degrading_again_alerts_twice()
    {
        var api = new FakeApi(("at_me", null));
        var alerts = new FakeAlertSink();
        var monitor = await NewMonitorAsync(api, alerts, useOfficialQq: true, GroupA);

        // 首轮就已经是坏的 → 也要报（"重启后才发现的坏状态"同样该有人知道）
        await monitor.PollOnceAsync();
        Assert.Single(alerts.Raised);

        // 回到 all：只记日志，不告警
        api.Set(GroupA, "all");
        await monitor.PollOnceAsync();
        Assert.Single(alerts.Raised);

        // 又坏了：这是**新的**一次状态变化，必须再报
        api.Set(GroupA, "none");
        await monitor.PollOnceAsync();
        Assert.Equal(2, alerts.Raised.Count);
    }

    [Fact]
    public async Task Query_failures_are_logged_but_never_alerted()
    {
        var api = new FakeApi(("all", new InvalidOperationException("网关断了")));
        var alerts = new FakeAlertSink();
        var monitor = await NewMonitorAsync(api, alerts, useOfficialQq: true, GroupA);

        await monitor.PollOnceAsync();
        await monitor.PollOnceAsync();

        Assert.Equal(2, api.BotStateCalls);   // 每轮都重试
        Assert.Empty(alerts.Raised);          // 但一条告警都不刷
    }

    [Fact]
    public async Task Non_official_driver_never_queries_anything()
    {
        var api = new FakeApi(("at_me", null));
        var alerts = new FakeAlertSink();

        // 通道对象**在位**（未启用驱动也可能被注册），但驱动不是 official
        var monitor = await NewMonitorAsync(api, alerts, useOfficialQq: false, GroupA);

        Assert.False(monitor.IsEnabled);

        await monitor.PollOnceAsync();
        Assert.Equal(0, api.BotStateCalls);
        Assert.Empty(alerts.Raised);

        // 后台循环同样什么都不做：直接返回，不等 10 分钟、也不查
        await monitor.StartAsync(CancellationToken.None);
        await monitor.StopAsync(CancellationToken.None);
        Assert.Equal(0, api.BotStateCalls);
    }

    [Fact]
    public async Task Only_groups_in_the_allow_list_are_checked()
    {
        var api = new FakeApi(("all", null));
        var alerts = new FakeAlertSink();
        var monitor = await NewMonitorAsync(api, alerts, useOfficialQq: true, GroupA);

        await monitor.PollOnceAsync();

        // 清单里只有 GroupA：GroupB 一次都不该被查（清单外的群本来就不回，白烧配额）
        Assert.Equal(new[] { GroupA }, api.QueriedGroups);
        Assert.Empty(alerts.Raised);
    }

    [Fact]
    public async Task An_empty_allow_list_does_nothing()
    {
        var api = new FakeApi(("at_me", null));
        var alerts = new FakeAlertSink();
        var monitor = await NewMonitorAsync(api, alerts, useOfficialQq: true);   // 不放任何群

        await monitor.PollOnceAsync();

        Assert.Equal(0, api.BotStateCalls);
        Assert.Empty(alerts.Raised);
    }

    // ─────────────────────────── 帮手 ───────────────────────────

    private static async Task<QqBotRecvSettingMonitor> NewMonitorAsync(
        FakeApi api, FakeAlertSink alerts, bool useOfficialQq, params string[] scopeGroups)
    {
        var settings = new MemorySettings();
        if (scopeGroups.Length > 0)
        {
            await settings.SetAsync(
                AccessKeys.ScopeGroups(AccessKeys.QqBotPlatform),
                string.Join(',', scopeGroups));
        }

        return new QqBotRecvSettingMonitor(
            settings,
            Logger,
            useOfficialQq ? NewChannel(api) : null,
            useOfficialQq,
            alerts);
    }

    private static QqBotChannel NewChannel(FakeApi api) =>
        new(
            Options,
            new FakeTransport(),
            new QqBotAuth(new ThrowingEndpoint()),
            api,
            new QqBotMediaUploader(api, TimeProvider.System, Logger),
            Logger,
            TimeProvider.System);

    /// <summary>假官方 API：按群回答 <c>bot_state</c>（内容可中途改），**不发任何网络请求**。</summary>
    private sealed class FakeApi : IQqBotApiClient
    {
        private readonly Dictionary<string, (string Setting, Exception? Error)> _states =
            new(StringComparer.Ordinal);

        private readonly string _defaultSetting;

        private readonly Exception? _defaultError;

        public FakeApi((string Setting, Exception? Error) defaultState)
        {
            _defaultSetting = defaultState.Setting;
            _defaultError = defaultState.Error;
        }

        public List<string> QueriedGroups { get; } = [];

        public int BotStateCalls => QueriedGroups.Count;

        public void Set(string groupOpenId, string setting) =>
            _states[groupOpenId] = (setting, null);

        public Task<QqBotGatewayInfo> GetGatewayAsync(CancellationToken ct) =>
            Task.FromResult(new QqBotGatewayInfo { Url = "wss://example.invalid/websocket" });

        public Task<QqBotSendResponse> SendMessageAsync(
            bool isGroup, string openId, JsonObject body, CancellationToken ct) =>
            Task.FromResult(new QqBotSendResponse { Id = "MSG_ID" });

        public Task<QqBotMediaUploadResult> UploadFileAsync(
            bool isGroup, string openId, int fileType, string url, CancellationToken ct) =>
            throw new NotSupportedException("本组用例不上传文件。");

        public Task<QqBotGroupInfoDto?> GetGroupInfoAsync(string groupOpenId, CancellationToken ct) =>
            Task.FromResult<QqBotGroupInfoDto?>(null);

        public Task<QqBotBotStateDto?> GetBotStateAsync(string groupOpenId, CancellationToken ct)
        {
            QueriedGroups.Add(groupOpenId);

            var (setting, error) = _states.TryGetValue(groupOpenId, out var state)
                ? state
                : (_defaultSetting, _defaultError);

            return error is not null
                ? Task.FromException<QqBotBotStateDto?>(error)
                : Task.FromResult<QqBotBotStateDto?>(new QqBotBotStateDto { RecvMsgSetting = setting });
        }

        public Task<QqBotUserInfoDto?> GetUserInfoAsync(string userOpenId, CancellationToken ct) =>
            Task.FromResult<QqBotUserInfoDto?>(null);
    }

    /// <summary>记下所有告警的假出口（真正投递由 OwnerAlertService 负责，这里只关心"报了没"）。</summary>
    private sealed class FakeAlertSink : IAlertSink
    {
        public List<AlertMessage> Raised { get; } = [];

        public Task<bool> RaiseAsync(AlertMessage alert, CancellationToken ct = default)
        {
            Raised.Add(alert);
            return Task.FromResult(true);
        }
    }

    /// <summary>内存 KV（只用于喂放行清单）。</summary>
    private sealed class MemorySettings : IRuntimeSettingsStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        private readonly object _gate = new();

        public Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            lock (_gate)
            {
                return Task.FromResult<string?>(_values.TryGetValue(key, out var value) ? value : null);
            }
        }

        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _values[key] = value;
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>通道构造需要 token 源；这些用例不发 WS，一到就炸（从而证明"没连"）。</summary>
    private sealed class ThrowingEndpoint : IQqBotTokenEndpoint
    {
        public Task<QqBotToken> FetchAsync(CancellationToken ct) =>
            throw new InvalidOperationException("测试不该真的去取 token");
    }

    private sealed class FakeTransport : IClientTransport
    {
        public Func<JsonNode, ValueTask>? EventHandler { get; set; }

        public bool IsConnected => false;

        public Task Completion => Task.CompletedTask;

        public event Action<WebSocketTransportState>? StateChanged
        {
            add { }
            remove { }
        }

        public Task ConnectAsync(Uri uri, string? accessToken = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public void Attach(WebSocket socket)
        {
        }

        public Task SendAsync(JsonNode message) => Task.CompletedTask;

        public Task CloseAsync(WebSocketCloseStatus status) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
