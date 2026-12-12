using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Server.Alerts;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Server.External;
using ZipperAIQQ.Server.Feedback;
using ZipperAIQQ.Server.Scheduler;
using ZipperAIQQ.Storage.Alerts;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Owners;
using ZipperAIQQ.Storage.Schedules;
using ZipperAIQQ.Storage.Settings;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// B4 · 主动推送在官方通道上的适配。
/// </summary>
/// <remarks>
/// <para>
/// 三块口径各自钉死：① 开关预检（群 / 单聊 / 保守侧 / 被动回复不查）；
/// ② <c>40034100</c> / <c>40034105</c> 翻成人话；③ 四处主动发起点（定时任务 / 告警 / 外部代发 /
/// 主人反馈）真的接上了预检，而 <c>qq</c> / <c>douyin</c> 一行没变。
/// </para>
/// <para>
/// <b>零真实网络</b>：官方通信用真 <see cref="QqBotChannel"/>，但底下的
/// <see cref="IQqBotApiClient"/> / 传输层 / token 端点全是假的（同 <c>QqBotChannelTests</c> 的做法）。
/// </para>
/// </remarks>
public sealed class QqBotProactiveSendTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private static QqBotOptions Options => new()
    {
        AppId = "app",
        AppSecret = "secret",
        WebSocketUrl = "wss://example.invalid/websocket",
    };

    // ─────────────────────────── 预检：群 ───────────────────────────

    [Fact]
    public async Task 群开关关着_不发并给出可读原因()
    {
        var api = new FakeApi
        {
            BotStateResult = new QqBotBotStateDto { AllowProactiveMsg = false, MemberRole = "member" },
        };

        var check = await Guard(api).CheckAsync(Group(), SendSemantics.Proactive);

        Assert.False(check.Allowed);
        Assert.Contains("未允许机器人主动发言", check.Reason, StringComparison.Ordinal);
        Assert.Contains("群主", check.Reason, StringComparison.Ordinal);

        // 预检**只是查询**：一条消息都不该发出去
        Assert.Empty(api.Sent);
        Assert.Equal(1, api.BotStateCalls);
        Assert.Equal(0, api.UserInfoCalls);
    }

    [Fact]
    public async Task 群开关开着_放行()
    {
        var api = new FakeApi { BotStateResult = new QqBotBotStateDto { AllowProactiveMsg = true } };

        var check = await Guard(api).CheckAsync(Group(), SendSemantics.Proactive);

        Assert.True(check.Allowed);
        Assert.Null(check.Reason);
        Assert.Equal(1, api.BotStateCalls);
    }

    [Fact]
    public async Task 群状态查不到_不发()
    {
        // 平台回 404（群散了 / 机器人被移出）时 API 返回 null，不是异常
        var api = new FakeApi { BotStateResult = null };

        var check = await Guard(api).CheckAsync(Group(), SendSemantics.Proactive);

        Assert.False(check.Allowed);
        Assert.Contains("查不到该群的机器人状态", check.Reason, StringComparison.Ordinal);
        Assert.Empty(api.Sent);
    }

    // ─────────────────────────── 预检：单聊 ───────────────────────────

    [Fact]
    public async Task 单聊开关关着_不发并给出可读原因()
    {
        var api = new FakeApi { UserInfoResult = new QqBotUserInfoDto { AllowProactiveMsg = false } };

        var check = await Guard(api).CheckAsync(Private(), SendSemantics.Proactive);

        Assert.False(check.Allowed);
        Assert.Contains("未允许主动推送", check.Reason, StringComparison.Ordinal);
        Assert.Empty(api.Sent);
        Assert.Equal(1, api.UserInfoCalls);
        Assert.Equal(0, api.BotStateCalls);      // 单聊不该去查群接口
    }

    [Fact]
    public async Task 单聊开关开着_放行()
    {
        var api = new FakeApi { UserInfoResult = new QqBotUserInfoDto { AllowProactiveMsg = true } };

        var check = await Guard(api).CheckAsync(Private(), SendSemantics.Proactive);

        Assert.True(check.Allowed);
        Assert.Equal(1, api.UserInfoCalls);
    }

    // ───────────────────── 预检：不该查的情形（验收 ④ / 要求 5）─────────────────────

    [Fact]
    public async Task 被动回复不走预检_一次开关查询都不发()
    {
        // 有 msg_id 就是被动回复：平台对它没有"主动消息开关"这道闸
        var api = new FakeApi();

        var check = await Guard(api).CheckAsync(Group(), SendSemantics.PassiveReply);

        Assert.True(check.Allowed);
        Assert.Equal(0, api.BotStateCalls);
        Assert.Equal(0, api.UserInfoCalls);
        Assert.Empty(api.Sent);
    }

    [Theory]
    [InlineData("qq")]
    [InlineData("douyin")]
    public async Task 非官方平台一律放行_且不查开关(string platform)
    {
        // 要求 5：qq（NapCat）/ 抖音的既有路径行为不能变
        var api = new FakeApi();
        var chat = new ChatRef { Platform = platform, Type = ChatType.Group, Id = "123456" };

        var check = await Guard(api).CheckAsync(chat, SendSemantics.Proactive);

        Assert.True(check.Allowed);
        Assert.Equal(0, api.BotStateCalls);
        Assert.Equal(0, api.UserInfoCalls);
    }

    // ─────────────────────────── 预检：查不到时怎么处理 ───────────────────────────

    [Fact]
    public async Task 查不到开关时保守不发_并说明是查询失败()
    {
        // 取舍：查不到（网络 / token / 抖动）→ **不发**（理由见 QqBotProactiveSendGuard 类注释）
        var api = new FakeApi
        {
            BotStateError = new ChannelUnavailableException("qqbot", "网关已断开"),
        };

        var check = await Guard(api).CheckAsync(Group(), SendSemantics.Proactive);

        Assert.False(check.Allowed);
        Assert.Contains("查询机器人主动消息开关失败", check.Reason, StringComparison.Ordinal);
        Assert.Contains("网关已断开", check.Reason, StringComparison.Ordinal);
        Assert.Empty(api.Sent);
    }

    [Fact]
    public async Task 官方通道没启用时不发_并指出是驱动没切()
    {
        var guard = new QqBotProactiveSendGuard(qqbot: null, Logger);

        var check = await guard.CheckAsync(Group(), SendSemantics.Proactive);

        Assert.False(check.Allowed);
        Assert.Contains("QQ 官方通道没有启用", check.Reason, StringComparison.Ordinal);
    }

    // ─────────────────────────── 错误码 → 人话（要求 2）───────────────────────────

    [Fact]
    public void 无权限码翻成可读文案_且不把原始码丢给用户()
    {
        var exception = QqBotFailureMapper.ToException(
            QqBotChannel.PlatformName, QqBotFailureMapper.ProactiveNotAllowed, 200, "no permission");

        var text = ProactiveFailureText.Explain(exception);

        Assert.Contains("该会话未允许主动消息", text, StringComparison.Ordinal);
        Assert.DoesNotContain("40034105", text, StringComparison.Ordinal);   // 码值只留日志

        Assert.True(ProactiveFailureText.IsDenied(exception));
        Assert.True(ProactiveFailureText.IsUnretryable(exception));         // Q-4：不重试
    }

    [Fact]
    public void 超频控码翻成可读文案()
    {
        var exception = QqBotFailureMapper.ToException(
            QqBotChannel.PlatformName, QqBotFailureMapper.ProactiveRateLimited, 200, "frequency limited");

        var text = ProactiveFailureText.Explain(exception);

        Assert.Contains("超出频率限制", text, StringComparison.Ordinal);
        Assert.DoesNotContain("40034100", text, StringComparison.Ordinal);
        Assert.True(ProactiveFailureText.IsRateLimited(exception));
        Assert.True(ProactiveFailureText.IsUnretryable(exception));
    }

    [Fact]
    public void 其它失败原样透出_仍按可重试处理()
    {
        var exception = new ChannelSendFailedException("qqbot", "平台抖了一下");

        Assert.Equal("平台抖了一下", ProactiveFailureText.Explain(exception));
        Assert.False(ProactiveFailureText.IsUnretryable(exception));
    }

    // ─────────────────────────── 定时任务（验收 A-15 / A-16）───────────────────────────

    [Fact]
    public async Task 定时任务_预检拦下时不叫模型也不发()
    {
        const string Reason = "该群未允许机器人主动发言（群主可在机器人资料页开启「机器人主动发言」），这条主动消息没有发送";

        var agent = new FakeAgent { Result = () => new AgentRunResult("不该被调用", 1) };
        var channel = new FakeChannel();
        var executions = new FakeExecutions();
        var guard = new FakeGuard { Rule = _ => ProactiveSendCheck.Blocked(Reason) };

        var executor = new ScheduleAgentExecutor(
            new FakePool(agent), channel, executions, Logger, health: null, proactive: guard);

        var result = await executor.ExecuteAsync(TaskFor("qqbot", ChatType.Group, "GROUP_OPENID"), CancellationToken.None);

        Assert.Equal(ScheduleExecutionOutcome.ProactiveBlocked, result.Outcome);
        Assert.Equal(Reason, result.Detail);

        // 开关关着时白叫一次模型 = 白烧钱，所以预检必须在投 Agent 之前
        Assert.Equal(0, agent.RunCount);
        Assert.Empty(channel.Sent);

        // 定时任务发的是主动消息：语义要报对，否则预检会误判
        Assert.Equal(SendSemantics.Proactive, guard.LastSemantics);

        var row = Assert.Single(executions.Rows);
        Assert.Equal("ProactiveBlocked", row.Outcome);
        Assert.Equal(Reason, row.Detail);
    }

    [Fact]
    public async Task 定时任务_预检放行后照旧发()
    {
        var agent = new FakeAgent { Result = () => new AgentRunResult("发了", 1) };
        var channel = new FakeChannel();
        var executions = new FakeExecutions();
        var guard = new FakeGuard();      // 默认放行

        var executor = new ScheduleAgentExecutor(
            new FakePool(agent), channel, executions, Logger, health: null, proactive: guard);

        var result = await executor.ExecuteAsync(TaskFor("qqbot", ChatType.Private, "OPENID"), CancellationToken.None);

        Assert.Equal(ScheduleExecutionOutcome.Sent, result.Outcome);
        Assert.Equal(1, guard.Calls);
        Assert.Equal(1, agent.RunCount);
    }

    [Fact]
    public async Task 轮询器_主动消息被拒立即停用且不延后重试()
    {
        // Q-4：不延后重试 —— 否则就成了"过一会儿莫名冒一句"
        var store = new FakeScheduleStore { Due = [TaskFor("qqbot", ChatType.Group, "GROUP_OPENID")] };
        var executor = new FakeExecutor
        {
            Result = new ScheduleExecutionResult(
                ScheduleExecutionOutcome.ProactiveBlocked,
                "该群未允许机器人主动发言（群主可在机器人资料页开启「机器人主动发言」），这条主动消息没有发送"),
        };
        var alerts = new FakeAlerts();

        var poller = new SchedulePoller(store, executor, Logger, alerts);
        using var cts = new CancellationTokenSource();

        await poller.StartAsync(cts.Token);
        var finished = await Task.WhenAny(store.FailedSignal.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        await poller.StopAsync(CancellationToken.None);
        poller.Dispose();

        Assert.Same(store.FailedSignal.Task, finished);
        Assert.Equal(new[] { 7L }, store.FailedIds);
        Assert.Empty(store.Rescheduled);      // 关键：没有推后
        Assert.False(store.MarkedDone);

        var alert = Assert.Single(alerts.Raised);
        Assert.Equal(AlertKind.ScheduleFailBurst, alert.Kind);
        Assert.Contains("无法发出主动消息", alert.Text, StringComparison.Ordinal);
        Assert.Contains("未允许机器人主动发言", alert.Text, StringComparison.Ordinal);
    }

    // ─────────────────────────── 告警降级链（A-17）───────────────────────────

    [Fact]
    public async Task 告警_qqbot被拦时降级到抖音()
    {
        var owners = new FakeOwners(
            new OwnerAccount("qqbot", "OWNER_OPENID"),
            new OwnerAccount("douyin", "OWNER_UID"));

        // 两条平台都要真的"有通道"，否则降级目标会被 OwnerAlertService 过滤掉
        var channel = new FakeChannel("qqbot", ["qqbot", "douyin"]);
        var alerts = new FakeAlertStore();
        var guard = new FakeGuard
        {
            Rule = chat => string.Equals(chat.Platform, "qqbot", StringComparison.OrdinalIgnoreCase)
                ? ProactiveSendCheck.Blocked("该会话未允许主动消息（群主或用户没开「主动推送」开关），本次没有发送")
                : ProactiveSendCheck.Ok,
        };

        var service = new OwnerAlertService(
            alerts,
            owners,
            channel,
            new ChannelHealthRegistry(new ChannelReliabilityOptions()),
            new FakeSettings(),
            new AlertOptions { SuppressMinutes = 0 },
            Logger,
            events: null,
            proactive: guard);

        var ok = await service.RaiseAsync(new AlertMessage(AlertKind.ChannelDown, "qqbot", "通道挂了", Now));

        // 降级链照旧：qqbot 被拦 → 抖音成功，主人至少收到一份
        Assert.True(ok);
        var sent = Assert.Single(channel.Sent);
        Assert.Equal("douyin", sent.Chat.Platform);

        // 被拦的那一跳必须留可读原因（不是"未知错误"）
        var blocked = Assert.Single(alerts.Rows, r => !r.Ok && r.Platform == "qqbot");
        Assert.Contains("未允许主动消息", blocked.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 告警_qq平台接上真守卫也不受影响()
    {
        // 要求 5 的回归：qq（NapCat）没有主动消息开关这回事 —— 真守卫对它是直通
        var api = new FakeApi { BotStateResult = new QqBotBotStateDto { AllowProactiveMsg = false } };

        var channel = new FakeChannel();
        var service = new OwnerAlertService(
            new FakeAlertStore(),
            new FakeOwners(new OwnerAccount("qq", "10001")),
            channel,
            new ChannelHealthRegistry(new ChannelReliabilityOptions()),
            new FakeSettings(),
            new AlertOptions { SuppressMinutes = 0 },
            Logger,
            events: null,
            proactive: new QqBotProactiveSendGuard(CreateChannel(api), Logger));

        var ok = await service.RaiseAsync(new AlertMessage(AlertKind.ChannelDown, "qq", "通道挂了", Now));

        Assert.True(ok);
        Assert.Equal("qq", Assert.Single(channel.Sent).Chat.Platform);
        Assert.Equal(0, api.BotStateCalls);
    }

    // ─────────────────────────── 外部代发（A-18）───────────────────────────

    [Fact]
    public async Task 外部代发_认qqbot前缀且被拦时说清原因()
    {
        const string Id = "5B07FB870B26AEB0BFF67D5B894AFAFE";
        var channel = new FakeChannel();
        var settings = new FakeSettings();
        var server = new ServerOptions
        {
            NapCatWebSocketUrl = "ws://127.0.0.1:1",
            LlmApiKey = "test",
            LlmBaseUrl = "https://example.invalid",
            LlmModel = "test-model",
            QqDriver = QqDriver.Official,
            ExternalAllowSend = true,
        };

        var guard = new FakeGuard
        {
            Rule = _ => ProactiveSendCheck.Blocked(
                "该用户未允许主动推送（可在机器人资料页开启「允许主动推送」），这条主动消息没有发送"),
        };

        var handler = new ExternalCommandHandler(
            channel,
            new ExternalOptionsService(settings, server, new FakeProtector(), Logger),
            new OwnerFeedbackService(settings, new FakeMessageStore(), channel, Logger),
            Logger,
            server,
            guard);

        var session = new ExternalSession(Guid.NewGuid(), "test");

        var payload = JsonSerializer.Serialize(new
        {
            type = "send",
            data = new
            {
                requestId = "r1",
                session = $"{QqBotChannel.PlatformName}:p{Id}",
                text = "帮忙发一条",
            },
        });

        await handler.HandleAsync(session, payload, CancellationToken.None);

        Assert.True(session.Reader.TryRead(out var frame));
        using var document = JsonDocument.Parse(frame!);
        var data = document.RootElement.GetProperty("data");

        Assert.False(data.GetProperty("ok").GetBoolean());
        Assert.Equal("r1", data.GetProperty("requestId").GetString());

        var error = data.GetProperty("error").GetString();
        Assert.Contains("未允许主动推送", error!, StringComparison.Ordinal);
        Assert.DoesNotContain("不认识", error!, StringComparison.Ordinal);   // 前缀认得了，才走到开关这一步

        Assert.Empty(channel.Sent);
        Assert.Equal("qqbot", guard.LastChat!.Platform);
        Assert.Equal(Id, guard.LastChat.Id);
    }

    // ─────────────────────────── 主人反馈默认类型（Q-5）───────────────────────────

    [Fact]
    public async Task 主人反馈默认类型_是入群退群与加群申请()
    {
        Assert.Equal("GroupIncrease,GroupDecrease,GroupRequest", OwnerFeedbackService.DefaultTypes);

        var service = new OwnerFeedbackService(
            new FakeSettings(), new FakeMessageStore(), new FakeChannel(), Logger);

        var types = await service.GetTypesAsync("qqbot");

        Assert.Contains("GroupIncrease", types);
        Assert.Contains("GroupDecrease", types);
        Assert.Contains("GroupRequest", types);

        // 官方平台没有撤回事件（实测 12 s 零事件），所以它不该再是默认值
        Assert.DoesNotContain("MessageRecalled", types);
    }

    [Fact]
    public async Task 主人反馈旧键MessageRecalled仍能读()
    {
        // 旧配置保留：读得出来，只是官方通道上永远不会被触发
        var settings = new FakeSettings().Set(OwnerFeedbackService.LegacyTypesKey, "MessageRecalled");

        var service = new OwnerFeedbackService(settings, new FakeMessageStore(), new FakeChannel(), Logger);

        var types = await service.GetTypesAsync("qq");

        Assert.Contains("MessageRecalled", types);
    }

    // ─────────────────────────── 测试替身 ───────────────────────────

    private static readonly DateTimeOffset Now = new(2026, 12, 12, 20, 0, 0, TimeSpan.FromHours(8));

    private static ChatRef Group(string id = "GROUP_OPENID") =>
        new() { Platform = QqBotChannel.PlatformName, Type = ChatType.Group, Id = id };

    private static ChatRef Private(string id = "USER_OPENID") =>
        new() { Platform = QqBotChannel.PlatformName, Type = ChatType.Private, Id = id };

    private static QqBotProactiveSendGuard Guard(FakeApi api) =>
        new(CreateChannel(api), Logger);

    private static QqBotChannel CreateChannel(FakeApi api) =>
        new(
            Options,
            new FakeTransport(),
            new QqBotAuth(new ThrowingEndpoint()),
            api,
            new QqBotMediaUploader(api, TimeProvider.System, Logger),
            Logger,
            TimeProvider.System);

    private static ScheduledTask TaskFor(string platform, ChatType type, string id) =>
        new(
            Id: 7,
            Chat: new ChatRef { Platform = platform, Type = type, Id = id },
            Content: "该睡觉了",
            MentionUserId: null,
            Repeat: ScheduleRepeat.Once,
            IntervalMinutes: 0,
            NextRunAt: DateTimeOffset.UtcNow,
            CreatedAt: DateTimeOffset.UtcNow.AddHours(-1),
            CreatedBy: id,
            Status: ScheduleStatus.Pending);

    /// <summary>假守卫：按会话决定放行 / 拦下，并记录调用参数。</summary>
    private sealed class FakeGuard : IProactiveSendGuard
    {
        public Func<ChatRef, ProactiveSendCheck> Rule { get; set; } = _ => ProactiveSendCheck.Ok;

        public ProactiveSendCheck Result { set => Rule = _ => value; }

        public int Calls { get; private set; }

        public SendSemantics LastSemantics { get; private set; }

        public ChatRef? LastChat { get; private set; }

        public Task<ProactiveSendCheck> CheckAsync(
            ChatRef chat, SendSemantics semantics, CancellationToken ct = default)
        {
            Calls++;
            LastSemantics = semantics;
            LastChat = chat;
            return Task.FromResult(Rule(chat));
        }
    }

    /// <summary>
    /// 假通道。<paramref name="platforms"/> 不给时只报自己那一个平台 ——
    /// 与 <see cref="IMessageChannel.Platforms"/> 的默认实现同口径。
    /// ⚠️ 想让它"能投到别的平台"就必须把那些平台列进来：2026-12-13 起
    /// <c>OwnerAlertService</c> 会按 <c>Platforms</c> 过滤掉没有通道的平台（退役平台不再当目标）。
    /// </summary>
    private sealed class FakeChannel(string platform = "qq", IReadOnlyList<string>? platforms = null)
        : IMessageChannel
    {
        public List<OutgoingMessage> Sent { get; } = [];

        public string Platform => platform;

        public IReadOnlyList<string> Platforms { get; } = platforms ?? [platform];

        public ChannelCapabilities Capabilities => ChannelCapabilities.Text;

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SendAsync(OutgoingMessage message, CancellationToken ct)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>假官方 API：只回答"开关查得到 / 查不到 / 报错"三件事，**不发任何网络请求**。</summary>
    private sealed class FakeApi : IQqBotApiClient
    {
        public QqBotBotStateDto? BotStateResult { get; set; }

        public QqBotUserInfoDto? UserInfoResult { get; set; }

        public Exception? BotStateError { get; set; }

        public int BotStateCalls { get; private set; }

        public int UserInfoCalls { get; private set; }

        public List<(bool IsGroup, string OpenId, JsonObject Body)> Sent { get; } = [];

        public Task<QqBotGatewayInfo> GetGatewayAsync(CancellationToken ct) =>
            Task.FromResult(new QqBotGatewayInfo { Url = "wss://example.invalid/websocket" });

        public Task<QqBotSendResponse> SendMessageAsync(
            bool isGroup, string openId, JsonObject body, CancellationToken ct)
        {
            Sent.Add((isGroup, openId, body));
            return Task.FromResult(new QqBotSendResponse { Id = "MSG_ID" });
        }

        public Task<QqBotMediaUploadResult> UploadFileAsync(
            bool isGroup, string openId, int fileType, string url, CancellationToken ct) =>
            throw new NotSupportedException("预检测试不上传文件。");

        public Task<QqBotGroupInfoDto?> GetGroupInfoAsync(string groupOpenId, CancellationToken ct) =>
            Task.FromResult<QqBotGroupInfoDto?>(null);

        public Task<QqBotBotStateDto?> GetBotStateAsync(string groupOpenId, CancellationToken ct)
        {
            BotStateCalls++;

            return BotStateError is { } error
                ? Task.FromException<QqBotBotStateDto?>(error)
                : Task.FromResult(BotStateResult);
        }

        public Task<QqBotUserInfoDto?> GetUserInfoAsync(string userOpenId, CancellationToken ct)
        {
            UserInfoCalls++;
            return Task.FromResult(UserInfoResult);
        }
    }

    /// <summary>通道构造需要 token 源；这些用例不发 WS，一到就炸。</summary>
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

    private sealed class FakeSettings : IRuntimeSettingsStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public FakeSettings Set(string key, string value)
        {
            _values[key] = value;
            return this;
        }

        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(_values.TryGetValue(key, out var value) ? value : null);

        public Task SetAsync(string key, string? value, CancellationToken ct = default)
        {
            if (value is null)
            {
                _values.Remove(key);
            }
            else
            {
                _values[key] = value;
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>可逆的假加密（外部配置落库用；测试只关心能读回）。</summary>
    private sealed class FakeProtector : ISecretProtector
    {
        public string Protect(string plaintext) => "enc:" + plaintext;

        public string? Unprotect(string? cipher) =>
            cipher is not null && cipher.StartsWith("enc:", StringComparison.Ordinal)
                ? cipher["enc:".Length..]
                : cipher;
    }

    private sealed class FakeMessageStore : IMessageStore
    {
        public Task<long> AppendAsync(IncomingMessage message, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<long> AppendOutgoingAsync(
            OutgoingMessage message, string senderUserId, DateTimeOffset sentAt, CancellationToken ct = default) =>
            Task.FromResult(0L);

        public Task<long> AppendCommandAsync(
            OutgoingMessage message, string senderUserId, DateTimeOffset sentAt, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetRecentAsync(
            string sessionId, int limit, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetRangeAsync(
            string sessionId, DateTimeOffset? from, DateTimeOffset? to, int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetByIdsAsync(
            string sessionId, IReadOnlyList<long> ids, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StoredMessage?> FindByMessageIdAsync(
            string sessionId, string messageId, CancellationToken ct = default) =>
            Task.FromResult<StoredMessage?>(null);

        public Task<long> CountAsync(string sessionId, CancellationToken ct = default) => Task.FromResult(0L);

        public Task<IReadOnlyList<StoredMessage>> SearchAsync(
            string sessionId, string keyword, int limit, DateTimeOffset? from, DateTimeOffset? to,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> SearchAcrossSessionsAsync(
            string keyword, int limit, string? platform, string? sessionId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> PurgeAsync(string sessionId, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class FakeAlertStore : IAlertStore
    {
        public List<AlertRecord> Rows { get; } = [];

        public Task AppendAsync(AlertRecord record, CancellationToken ct = default)
        {
            Rows.Add(record);
            return Task.CompletedTask;
        }

        public Task<bool> ExistsRecentAsync(
            string kind, string? platform, DateTimeOffset since, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<AlertRecord>> ListRecentAsync(int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AlertRecord>>(Rows);
    }

    private sealed class FakeOwners(params OwnerAccount[] accounts) : IOwnerAccountStore
    {
        public Task<IReadOnlyList<OwnerAccount>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OwnerAccount>>(accounts);

        public Task<int> UpsertAsync(IEnumerable<OwnerAccount> toAdd, CancellationToken ct = default) =>
            Task.FromResult(0);
    }

    private sealed class FakeAlerts : IAlertSink
    {
        public List<AlertMessage> Raised { get; } = [];

        public Task<bool> RaiseAsync(AlertMessage alert, CancellationToken ct = default)
        {
            Raised.Add(alert);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeAgent : IChatAgent
    {
        public string SessionId => "qqbot:gGROUP_OPENID";

        public Func<AgentRunResult>? Result { get; set; }

        public int RunCount { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default)
        {
            RunCount++;
            return Task.FromResult(Result?.Invoke() ?? new AgentRunResult(null, 0));
        }

        public void ResetHistory()
        {
        }

        public void RememberCommand(string userMessage, string commandResponse)
        {
        }
    }

    private sealed class FakePool(IChatAgent agent) : IChatAgentPool
    {
        public IChatAgent GetOrCreate(ChatRef chat) => agent;

        public int LoadedCount => 1;
    }

    private sealed class FakeExecutions : IScheduleExecutionStore
    {
        public List<ScheduleExecution> Rows { get; } = [];

        public Task AppendAsync(ScheduleExecution execution, CancellationToken ct = default)
        {
            Rows.Add(execution);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ScheduleExecution>> ListRecentAsync(
            int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScheduleExecution>>(Rows);

        public Task<IReadOnlyList<ScheduleExecution>> ListByTaskAsync(
            long taskId, int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScheduleExecution>>(Rows);
    }

    private sealed class FakeExecutor : IScheduleExecutor
    {
        public ScheduleExecutionResult Result { get; set; } =
            new(ScheduleExecutionOutcome.Sent, null);

        public Task<ScheduleExecutionResult> ExecuteAsync(ScheduledTask task, CancellationToken ct) =>
            Task.FromResult(Result);
    }

    /// <summary>假任务仓储：只回答"有没有到期的"与记录三种收尾动作。</summary>
    private sealed class FakeScheduleStore : IScheduleStore
    {
        public IReadOnlyList<ScheduledTask> Due { get; set; } = [];

        public List<long> FailedIds { get; } = [];

        public List<DateTimeOffset> Rescheduled { get; } = [];

        public bool MarkedDone { get; private set; }

        public TaskCompletionSource FailedSignal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<long> CreateAsync(ScheduledTask task, CancellationToken ct = default) => Task.FromResult(0L);

        public Task<IReadOnlyList<ScheduledTask>> GetDueAsync(
            DateTimeOffset now, int limit, CancellationToken ct = default) =>
            Task.FromResult(Due);

        public Task<IReadOnlyList<ScheduledTask>> ListAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScheduledTask>>([]);

        public Task<bool> CancelAsync(long id, string sessionId, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task MarkDoneAsync(long id, CancellationToken ct = default)
        {
            MarkedDone = true;
            return Task.CompletedTask;
        }

        public Task MarkFailedAsync(long id, CancellationToken ct = default)
        {
            FailedIds.Add(id);
            FailedSignal.TrySetResult();
            return Task.CompletedTask;
        }

        public Task RescheduleAsync(long id, DateTimeOffset nextRunAt, CancellationToken ct = default)
        {
            Rescheduled.Add(nextRunAt);
            return Task.CompletedTask;
        }

        public Task<int> CountPendingAsync(CancellationToken ct = default) => Task.FromResult(Due.Count);

        public Task<ScheduledTask?> FindSimilarAsync(
            string sessionId, DateTimeOffset nextRunAt, ScheduleRepeat repeat, int intervalMinutes,
            TimeSpan tolerance, CancellationToken ct = default) => Task.FromResult<ScheduledTask?>(null);
    }
}
