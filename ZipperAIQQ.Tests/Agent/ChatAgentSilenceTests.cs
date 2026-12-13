using System.Reflection;
using Microsoft.Extensions.AI;
using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Agent.Embedding;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Agent.Memory;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Core.Events;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Embeddings;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Metrics;
using ZipperAIQQ.Storage.Personas;
using ZipperAIQQ.Storage.Schedules;
using ZipperAIQQ.Storage.Settings;
using ZipperAIQQ.Storage.Summaries;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// BUG-10：「QQ 通道定时给主人发 SKIP」——沉默哨兵不能变成一条走出消息。
/// </summary>
/// <remarks>
/// <para>
/// 这里验的是 <see cref="ChatAgent"/> 那三道闸（漂移重试 / 降级代发 / 历史）**真的**接线了：
/// 把任何一道写坏，下面第一条都会变红。第二條守住另一半 —— 普通聊天里主人只说一句 SKIP
/// 是他自己的原话，不能被吞掉。
/// </para>
/// <para>
/// 存储一律用真实 SQLite（临时库），假 store 只会证明"我写对了假实现"。
/// </para>
/// </remarks>
public sealed class ChatAgentSilenceTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-silence-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;
    private readonly SqliteDatabase _db;

    public ChatAgentSilenceTests()
    {
        _connectionString = $"Data Source={_dbPath}";
        _db = new SqliteDatabase(_connectionString, Logger);
    }

    public async Task InitializeAsync() =>
        await new DatabaseInitializer(_connectionString, Logger).InitializeAsync();

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
            // 连接池可能还持有句柄；临时文件删不掉不影响结论
        }
    }

    [Fact]
    public async Task ScheduleScope_SkipOnly_SendsNothingAndIsNotRetried()
    {
        var client = new SkipClient();

        var (channel, agent, result) = await RunAsync(client, inScheduleScope: true);

        // 定时任务的沉默信号：一条都不许发出去
        Assert.Empty(channel.Sent);
        Assert.Equal(0, result.MessagesSent);
        Assert.Equal("SKIP", result.FinalText);

        // 也不该走漂移重试：多问一次只会追加「请调用 send_message」，
        // 那正是把哨兵逼成一条真消息的地方（省下的调用次数就是判据的副作用）
        Assert.Equal(1, client.ReplyCalls);
    }

    [Fact]
    public async Task ScheduleScope_SkipIsNotWrittenToHistory()
    {
        var client = new SkipClient();

        var (_, agent, result) = await RunAsync(client, inScheduleScope: true);
        Assert.Equal(0, result.MessagesSent);

        // SKIP 不是"我说过的话"：留在历史里，下一轮会继续模仿它
        Assert.DoesNotContain(
            HistoryOf(agent),
            m => m.Role == ChatRole.Assistant && m.Text == "SKIP");
    }

    [Fact]
    public async Task WithoutScheduleScope_SkipIsStillDelivered()
    {
        // 与上面同一个模型输出，只是**不在定时任务作用域**里。
        // 现状（本次只给定时任务加闸）：普通聊天里主人真的只回一句 SKIP，那是他说的话 ——
        // 会先被漂移重试追问一次，再由降级代发原样发出。这条测试是**故意**锁住这个差异，
        // 免得哪天有人把闸门开成全局、把主人正常的"SKIP"整轮吞掉。
        var client = new SkipClient();

        var (channel, _, result) = await RunAsync(client, inScheduleScope: false);

        Assert.Equal(["SKIP"], channel.Sent);
        Assert.Equal(1, result.MessagesSent);
        Assert.Equal(2, client.ReplyCalls);   // 首轮 + 漂移重试各一次
    }

    // ── 装配 ──

    private async Task<(RecordingChannel Channel, ChatAgent Agent, AgentRunResult Result)> RunAsync(
        SkipClient client,
        bool inScheduleScope)
    {
        // ⚠️ AsyncLocal 在 await 之间是随执行上下文流动的，所以 scope 必须在**本方法内**开，
        // 且必须在 await 之前 —— 顺序颠倒就等于没开。
        using var scope = inScheduleScope ? ScheduleExecutionScope.Begin() : null;

        var settingsStore = new SqliteRuntimeSettingsStore(_db);
        var messages = new SqliteMessageStore(_db);
        var summaries = new SqliteSummaryStore(_db);
        var embeddings = new SqliteEmbeddingStore(_db);
        var metrics = new SqliteMetricsStore(_db);
        var schedules = new SqliteScheduleStore(_db);
        var configs = new SqliteConfigStore(_db);
        var channel = new RecordingChannel();

        var deps = new ChatAgentDependencies
        {
            Client = new FakeProvider(client),
            Channel = channel,
            Store = messages,
            Gallery = new ZipperAIQQ.Agent.Gallery.ImageGallery(
                Path.Combine(Path.GetTempPath(), "zipper-silence-tests"), Logger),
            Retriever = new MemoryRetriever(new ThrowingEmbedding(), embeddings, messages, metrics, Logger),
            Summaries = new SummaryService(new FakeProvider(client), messages, summaries, metrics, Logger),
            SummaryStore = summaries,
            Personas = new DefaultPersonaStore(_db, new Persona("小衣", "【形象】猫耳少女。")),
            Metrics = metrics,
            Events = new EventBus(Logger),
            PermissionGate = new PermissionGate(),
            Policy = new ExecutionPolicy(settingsStore, ToolCatalog.All, Logger),
            Roles = new OwnerRoles(),
            Workspace = new WorkspacePathResolver(Path.Combine(Path.GetTempPath(), "zipper-silence-tests")),
            Schedules = schedules,
            ReplyLength = new ReplyLengthOptions(),
            Options = new ChatAgentOptions(),
            Logger = Logger,
        };

        var chat = TestData.PrivateChat();
        var agent = new ChatAgent(chat.SessionId, deps, configs, settingsStore);

        var result = await agent.RunAsync(new AgentRunRequest
        {
            Chat = chat,
            Sender = TestData.Sender(),
            UserText = "在吗",
            Now = DateTimeOffset.UtcNow,
        });

        return (channel, agent, result);
    }

    private static List<ChatMessage> HistoryOf(ChatAgent agent) =>
        (List<ChatMessage>)typeof(ChatAgent)
            .GetField("_history", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(agent)!;

    // ── fakes ──

    /// <summary>无论问几次都只回 <c>SKIP</c>（两种作用域下都是同一份模型输出）。</summary>
    private sealed class SkipClient : IChatClient
    {
        /// <summary>普通回复的调用次数（不含「重说一遍」那种专用调用）。</summary>
        public int ReplyCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ReplyCalls++;
            return Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, "SKIP")]));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FakeProvider(IChatClient client) : ZipperAIQQ.Agent.Llm.IChatClientProvider
    {
        public bool HasClient => true;

        public IChatClient Current => client;

        public string? CurrentModel => "fake";

        public Task<bool> ReloadAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class RecordingChannel : IMessageChannel
    {
        public List<string> Sent { get; } = [];

        public string Platform => "qq";

        public ChannelCapabilities Capabilities => ChannelCapabilities.Text;

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SendAsync(OutgoingMessage message, CancellationToken ct)
        {
            Sent.Add(string.Concat(message.Segments.OfType<TextSegment>().Select(s => s.Text)));
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>检索一律失败：ChatAgent 会吞掉并记 Warning（本组不验记忆）。</summary>
    private sealed class ThrowingEmbedding : IEmbeddingService
    {
        public int Dimension => 0;

        public ReadOnlyMemory<float> Embed(string text) => throw new NotSupportedException();
    }

    private sealed class OwnerRoles : IRoleResolver
    {
        public Role Resolve(string? userId, string platform) => Role.Owner;
    }
}
