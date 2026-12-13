using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Server.Mail;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Mails;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// B4 · 邮件汇总：转发平台按驱动推导（不写死 <c>qq</c>），以及主动消息预检。
/// </summary>
/// <remarks>
/// 用**真 <see cref="SqliteMailRepository"/> + 临时文件库**：核心承诺还是
/// 「没发出去就别标记已转发」，这正是仓储里的 <c>ForwardedAtMs</c>，假仓储证明不了。
/// 假通道 / 假守卫只替换外部副作用，**不打真实 QQ / 抖音，也不打真实 LLM**。
/// </remarks>
public sealed class MailDigestProactiveTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private const string QqBotOwner = "OWNER_OPENID";
    private const string DouyinOwner = "OWNER_UID";

    private readonly string _dbPath;
    private readonly SqliteDatabase _db;
    private readonly SqliteMailRepository _repository;

    private MailOptionsService _mailSwitch = null!;

    public MailDigestProactiveTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-mail-proactive-{Guid.NewGuid():N}.db");
        _db = new SqliteDatabase($"Data Source={_dbPath}", Logger);
        _repository = new SqliteMailRepository(_db);
    }

    public async Task InitializeAsync()
    {
        var initializer = new DatabaseInitializer($"Data Source={_dbPath}", Logger);
        await initializer.InitializeAsync();

        _mailSwitch = new MailOptionsService(new FakeSettings(), Options(), Logger);
        await _mailSwitch.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();

        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            try
            {
                File.Delete(_dbPath + suffix);
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响测试结论
            }
        }
    }

    // ───────────────────────── 平台按驱动走（要求 4）─────────────────────────

    [Fact]
    public async Task 官方驱动_汇总发到qqbot的主人()
    {
        await SeedMailAsync();
        var settings = new FakeSettings().Set("access.qqbot.owner", QqBotOwner);
        var channel = new FakeChannel("qq");     // 故意给一个"错"的通道平台：证明这里不靠 _channel.Platform

        var result = await Service(channel, settings, Server(QqDriver.Official)).FlushAsync(10);

        Assert.True(result.Sent);

        // 关键：**不能**用 _channel.Platform（那是 qq），要按驱动解析成 qqbot
        var sent = Assert.Single(channel.Sent);
        Assert.Equal(QqBotChannel.PlatformName, sent.Chat.Platform);
        Assert.Equal($"{QqBotChannel.PlatformName}:p{QqBotOwner}", sent.Chat.SessionId);
    }

    [Fact]
    public async Task 配置可覆盖_显式键优先于驱动()
    {
        await SeedMailAsync();
        var settings = new FakeSettings()
            .Set(MailDigestService.ForwardPlatformKey, "douyin")
            .Set("access.douyin.owner", DouyinOwner);
        var channel = new FakeChannel("qq");

        var result = await Service(channel, settings, Server(QqDriver.Official)).FlushAsync(10);

        // 覆盖键压过驱动推导：官方驱动下也能指定发到抖音
        Assert.True(result.Sent);
        Assert.Equal($"douyin:p{DouyinOwner}", Assert.Single(channel.Sent).Chat.SessionId);
    }

    [Fact]
    public async Task 没有主人时说不清是哪一平台()
    {
        // 官方驱动下"没配主人"要指名 qqbot —— 否则用户会去 qq 那边找
        await SeedMailAsync();
        var channel = new FakeChannel("qq");

        var result = await Service(channel, new FakeSettings(), Server(QqDriver.Official)).FlushAsync(10);

        Assert.False(result.Sent);
        Assert.Contains("还没有设置主人", result.Error, StringComparison.Ordinal);
        Assert.Contains(QqBotChannel.PlatformName, result.Error!, StringComparison.Ordinal);
        Assert.Empty(channel.Sent);
    }

    // ───────────────────────── 主动消息预检 ─────────────────────────

    [Fact]
    public async Task 开关关着_不发且给出可读原因_邮件仍待转发()
    {
        var mailId = await SeedMailAsync();
        var settings = new FakeSettings().Set("access.qqbot.owner", QqBotOwner);
        var channel = new FakeChannel("qq");
        var guard = new FakeGuard
        {
            Rule = _ => ProactiveSendCheck.Blocked(
                "该用户未允许主动推送（可在机器人资料页开启「允许主动推送」），这条主动消息没有发送"),
        };

        var result = await Service(channel, settings, Server(QqDriver.Official), guard).FlushAsync(10);

        Assert.False(result.Sent);
        Assert.Contains("未允许主动推送", result.Error!, StringComparison.Ordinal);
        Assert.Empty(channel.Sent);

        // 不静默丢：邮件还在待转队列里（开关打开后能补发）
        var summary = Assert.IsType<MailSummaryRow>((await _repository.GetAsync(mailId))?.Summary);
        Assert.Null(summary.ForwardedAt);
        Assert.Single(await _repository.GetPendingDigestAsync(10));
    }

    [Fact]
    public async Task 开关开着_照旧转发()
    {
        await SeedMailAsync();
        var settings = new FakeSettings().Set("access.qqbot.owner", QqBotOwner);
        var channel = new FakeChannel("qq");
        var guard = new FakeGuard();     // 默认放行

        var result = await Service(channel, settings, Server(QqDriver.Official), guard).FlushAsync(10);

        Assert.True(result.Sent);
        Assert.Equal(1, guard.Calls);
        Assert.Single(channel.Sent);
    }

    [Fact]
    public async Task 转发平台配到已退役的qq时按现役平台处理而不是每轮失败()
    {
        // B6 之后 `qq` 已无通道：库里若存着旧的 `qq` 覆盖键，原样发过去会撞
        // 「没有平台 qq 的通道」→ 每轮失败、邮件永远待转发（独立审查 P1-2）。
        // 修法是"本轮按现役平台处理 + 告警"，**不静默改写用户的配置**。
        await SeedMailAsync();
        var settings = new FakeSettings()
            .Set(MailDigestService.ForwardPlatformKey, "qq")
            .Set($"access.{QqBotChannel.PlatformName}.owner", QqBotOwner);
        var channel = new FakeChannel(QqBotChannel.PlatformName);

        var result = await Service(channel, settings, Server(QqDriver.Official)).FlushAsync(10);

        Assert.True(result.Sent);
        Assert.Equal($"{QqBotChannel.PlatformName}:p{QqBotOwner}", Assert.Single(channel.Sent).Chat.SessionId);
    }

    [Fact]
    public async Task 守卫只拦官方平台_其它平台按平台分流不受影响()
    {
        // 原意图保留：守卫的判断是**按平台**的，不能因为拦官方平台就把抖音一起拦了。
        await SeedMailAsync();
        var settings = new FakeSettings()
            .Set(MailDigestService.ForwardPlatformKey, "douyin")
            .Set("access.douyin.owner", DouyinOwner);
        var channel = new FakeChannel("douyin");
        var guard = new FakeGuard
        {
            Rule = chat => string.Equals(chat.Platform, QqBotChannel.PlatformName, StringComparison.Ordinal)
                ? ProactiveSendCheck.Blocked("官方平台被拦")
                : ProactiveSendCheck.Ok,
        };

        var result = await Service(channel, settings, Server(QqDriver.Official), guard).FlushAsync(10);

        Assert.True(result.Sent);
        Assert.Equal($"douyin:p{DouyinOwner}", Assert.Single(channel.Sent).Chat.SessionId);
    }

    // ───────────────────────── 测试数据与小工具 ─────────────────────────

    private static MailOptions Options() => new()
    {
        Enabled = true,
        SummaryEnabled = true,
        ForwardRetryCount = 0,
        // 关掉人格润色：测的是"发给谁 / 发不发"，不是 agent 的语气
        PersonaDigest = false,
    };

    private static ServerOptions Server(string driver) => new()
    {
        NapCatWebSocketUrl = "ws://127.0.0.1:1",
        LlmApiKey = "test",
        LlmBaseUrl = "https://example.invalid",
        LlmModel = "test-model",
        QqDriver = driver,
    };

    private MailDigestService Service(
        IMessageChannel channel,
        IRuntimeSettingsStore settings,
        ServerOptions server,
        IProactiveSendGuard? guard = null) =>
        new(
            settings,
            channel,
            _repository,
            Options(),
            _mailSwitch,
            new FakeAgentPool(),
            Logger,
            server,
            guard);

    private async Task<long> SeedMailAsync()
    {
        var mail = new IncomingMail
        {
            Chat = new ChatRef
            {
                Platform = "mail",
                Type = ChatType.Private,
                Id = $"qq-1/<{Guid.NewGuid():N}@example.com>",
            },
            OccurredAt = new DateTimeOffset(2026, 12, 12, 9, 30, 0, TimeSpan.FromHours(8)),
            EventId = $"<{Guid.NewGuid():N}@example.com>",
            AccountId = "qq-1",
            Subject = "季度发票",
            FromAddress = "sender@example.com",
            FromName = "发件人",
            BodyText = "发票待报销。",
            HasAttachments = false,
        };

        var id = await _repository.AppendAsync(mail)
            ?? throw new InvalidOperationException("测试种子邮件没写进库");

        await _repository.SaveSummaryAsync(id, "发票待报销", needsAction: false, status: "ok", error: null);

        return id;
    }

    private sealed class FakeGuard : IProactiveSendGuard
    {
        public Func<ChatRef, ProactiveSendCheck> Rule { get; set; } = _ => ProactiveSendCheck.Ok;

        public int Calls { get; private set; }

        public Task<ProactiveSendCheck> CheckAsync(
            ChatRef chat, SendSemantics semantics, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Rule(chat));
        }
    }

    private sealed class FakeChannel(string platform) : IMessageChannel
    {
        public List<OutgoingMessage> Sent { get; } = [];

        public string Platform => platform;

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

    /// <summary>人格 agent 的替身：这条路径用不到（<c>PersonaDigest=false</c>），只要求 ctor 不炸。</summary>
    private sealed class FakeAgentPool : IChatAgentPool
    {
        public IChatAgent GetOrCreate(ChatRef chat) => new FakeAgent();

        public int LoadedCount => 1;
    }

    private sealed class FakeAgent : IChatAgent
    {
        public string SessionId => "qq:p10001";

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AgentRunResult("不该被调用", 0));

        public void ResetHistory()
        {
        }

        public void RememberCommand(string userMessage, string commandResponse)
        {
        }
    }
}
