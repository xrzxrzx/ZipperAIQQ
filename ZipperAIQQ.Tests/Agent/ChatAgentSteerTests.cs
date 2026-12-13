using System.Text.Json;
using Microsoft.Extensions.AI;
using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Agent.Embedding;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Agent.Memory;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Steering;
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
/// BUG-06：插话「注入进模型」之后，到底有没有落地 —— 由 <see cref="ChatAgent"/> 记账。
/// </summary>
/// <remarks>
/// <para>
/// 判据只有一条：**发送成功**。所以这里两条路都要验一遍 ——
/// 工具路径（<c>send_message</c> 的 <c>onSent</c>）与降级代发路径（<c>TrySendAsync</c>）。
/// 反过来，模型一个字都没发出去时必须**退回队列**，不许静默丢。
/// </para>
/// <para>
/// 链路照生产装配：<c>FunctionInvokingChatClient(SteeringChatClient(raw))</c>
/// （见 <c>ChatClientFactory</c>）—— 顺序写反了注入就不会落在每次工具循环上。
/// </para>
/// </remarks>
public sealed class ChatAgentSteerTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-steer-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;
    private readonly SqliteDatabase _db;

    public ChatAgentSteerTests()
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
    public async Task Tool_send_commits_in_flight_steer()
    {
        var client = new SendByToolClient();
        var queue = new SteerQueue();
        queue.Enqueue("顺便说一句，别太晚");

        var (channel, result) = await RunAsync(client, queue);

        // 模型通过 send_message 真的发了一条 —— 插话落了地
        Assert.Equal(["收到啦，这就来"], channel.Sent);
        Assert.Equal(1, result.MessagesSent);
        Assert.Equal(0, queue.InFlightCount);
        Assert.Empty(queue.RollbackInFlight());   // 不许再退回（否则下一轮会重复回答）
    }

    [Fact]
    public async Task Degraded_send_also_commits_in_flight_steer()
    {
        var client = new TextOnlyClient("我来啦");
        var queue = new SteerQueue();
        queue.Enqueue("顺便说一句，别太晚");

        var (channel, result) = await RunAsync(client, queue);

        // 模型没调工具、由我们代发：同样是「注入之后成功发出一条」，算落地
        Assert.Equal(["我来啦"], channel.Sent);
        Assert.Equal(1, result.MessagesSent);
        Assert.Equal(0, queue.InFlightCount);
        Assert.Empty(queue.RollbackInFlight());
    }

    [Fact]
    public async Task Nothing_sent_rolls_the_steer_back_for_the_next_turn()
    {
        // 模型返回空输出（例如命中风控的拒答）：注入发生了，但一个字都没发出去
        var client = new TextOnlyClient(string.Empty);
        var queue = new SteerQueue();
        queue.Enqueue("顺便说一句，别太晚");

        var (channel, result) = await RunAsync(client, queue);

        Assert.Empty(channel.Sent);
        Assert.Equal(0, result.MessagesSent);

        // 没落地 → 退回队列（不静默丢），下一轮由协调器取走并真正回复
        Assert.Equal(0, queue.InFlightCount);
        Assert.Equal(["顺便说一句，别太晚"], queue.Drain());
    }

    // ── 装配 ──

    private async Task<(RecordingChannel Channel, AgentRunResult Result)> RunAsync(
        IChatClient raw, SteerQueue queue)
    {
        var settingsStore = new SqliteRuntimeSettingsStore(_db);
        var messages = new SqliteMessageStore(_db);
        var summaries = new SqliteSummaryStore(_db);
        var embeddings = new SqliteEmbeddingStore(_db);
        var metrics = new SqliteMetricsStore(_db);
        var schedules = new SqliteScheduleStore(_db);
        var configs = new SqliteConfigStore(_db);
        var channel = new RecordingChannel();

        // 生产装配顺序：工具循环在外、注入在内（ChatClientFactory）
        var chain = new FunctionInvokingChatClient(new SteeringChatClient(raw));

        var deps = new ChatAgentDependencies
        {
            Client = new FakeProvider(chain),
            Channel = channel,
            Store = messages,
            Gallery = new ZipperAIQQ.Agent.Gallery.ImageGallery(
                Path.Combine(Path.GetTempPath(), "zipper-steer-tests"), Logger),
            Retriever = new MemoryRetriever(new ThrowingEmbedding(), embeddings, messages, metrics, Logger),
            Summaries = new SummaryService(new FakeProvider(chain), messages, summaries, metrics, Logger),
            SummaryStore = summaries,
            Personas = new DefaultPersonaStore(_db, new Persona("小衣", "【形象】猫耳少女。")),
            Metrics = metrics,
            Events = new EventBus(Logger),
            PermissionGate = new PermissionGate(),
            Policy = new ExecutionPolicy(settingsStore, ToolCatalog.All, Logger),
            Roles = new OwnerRoles(),
            Workspace = new WorkspacePathResolver(Path.Combine(Path.GetTempPath(), "zipper-steer-tests")),
            Schedules = schedules,
            ReplyLength = new ReplyLengthOptions(),
            SteerQueues = _ => queue,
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

        return (channel, result);
    }

    // ── fakes ──

    /// <summary>第一次调用要求调 <c>send_message</c>，之后正常收尾。</summary>
    private sealed class SendByToolClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _calls++;

            if (_calls == 1)
            {
                var name = SendToolName(options);
                var call = new FunctionCallContent(
                    "call-1",
                    name,
                    new Dictionary<string, object?> { ["messages"] = new[] { "收到啦，这就来" } });

                return Task.FromResult(new ChatResponse(
                    new ChatMessage(ChatRole.Assistant, [call])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "已经说过了")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("本测试只跑非流式路径。");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>永远只回一段文本、从不调工具（<c>sent == 0</c> 会走降级 / 放弃）。</summary>
    private sealed class TextOnlyClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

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

    /// <summary>
    /// 从 options 里认出 <c>send_message</c>：按参数名 <c>messages</c> 找，
    /// 不写死 AIFunctionFactory 给 lambda 生成的函数名（那名字是实现细节，随时会变）。
    /// </summary>
    private static string SendToolName(ChatOptions? options)
    {
        var functions = options?.Tools?.OfType<AIFunction>() ?? Enumerable.Empty<AIFunction>();

        var tool = functions.FirstOrDefault(function =>
            function.JsonSchema.ValueKind == JsonValueKind.Object &&
            function.JsonSchema.TryGetProperty("properties", out var properties) &&
            properties.TryGetProperty("messages", out _));

        return tool?.Name
            ?? throw new InvalidOperationException("options.Tools 里没有带 messages 参数的工具（send_message 没接上）");
    }
}
