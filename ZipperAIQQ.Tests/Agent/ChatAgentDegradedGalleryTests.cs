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
/// BUG-9 的降级代发分支：只含查不到的图名的分条不能变成字面量，也不能连累别的分条。
/// </summary>
/// <remarks>
/// <para>
/// 生产实证：库里既有 <c>qq:</c> 会话的走出消息正文是 <c>[表情:叉腰]</c>，
/// 也有抖音入站占位 <c>[表情]</c> 被原样回吐。降级代发（连续两次没调 <c>send_message</c> 时由我们代发）
/// 与工具走**同一套解析**，所以这里必须同样"解析为空就跳过这一条"。
/// </para>
/// <para>
/// 2026-12-13 起标记换成 <c>[图:名字]</c>（<c>[表情:名字]</c> 只剩历史别名）：
/// 图名查不到时同样一条字节都不发。
/// </para>
/// <para>
/// 存储用真实 SQLite（临时库）：假 store 只能证明"我写对了假实现"。
/// </para>
/// </remarks>
public sealed class ChatAgentDegradedGalleryTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-gallery-{Guid.NewGuid():N}.db");
    private readonly string _workspaceRoot = Path.Combine(
        Path.GetTempPath(), $"zipper-gallery-ws-{Guid.NewGuid():N}");
    private readonly string _connectionString;
    private readonly SqliteDatabase _db;

    public ChatAgentDegradedGalleryTests()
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

        try
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录删不掉不算失败
        }
    }

    [Fact]
    public async Task DegradedSend_SkipsImageOnlyPart_AndDeliversTheRest()
    {
        // 按空行分成两条：第一条只有一枚查不到的图标记，第二条是正经话。
        var client = new FixedTextClient("[图:完全不存在的图]\n\n该起床啦");

        var (channel, _, result) = await RunAsync(client);

        // 只有第二条发出去：第一条解析为空 → 跳过，且不影响后面的分条
        Assert.Equal(["该起床啦"], channel.Sent);
        Assert.Equal(1, result.MessagesSent);
    }

    [Fact]
    public async Task DegradedSend_AllPartsAreImageOnly_SendsNothing()
    {
        var client = new FixedTextClient("[图:完全不存在的图]");

        var (channel, _, result) = await RunAsync(client);

        // 一条都发不出去，但也不算发送失败：通道没坏，是内容本身没法发
        Assert.Empty(channel.Sent);
        Assert.Equal(0, result.MessagesSent);
    }

    [Fact]
    public async Task DegradedSend_LegacyFaceAlias_WithUnknownName_SendsNothing()
    {
        // 历史提示词教过 [表情:名字]：图库里查不到时同样一个字节都不发（别名不能变成漏网的口子）
        var client = new FixedTextClient("[表情:叉腰]");

        var (channel, _, result) = await RunAsync(client);

        Assert.Empty(channel.Sent);
        Assert.Equal(0, result.MessagesSent);
    }

    // ── 装配 ──

    private async Task<(RecordingChannel Channel, ChatAgent Agent, AgentRunResult Result)> RunAsync(
        FixedTextClient client)
    {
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
            Gallery = new ZipperAIQQ.Agent.Gallery.ImageGallery(_workspaceRoot, Logger),
            Retriever = new MemoryRetriever(new ThrowingEmbedding(), embeddings, messages, metrics, Logger),
            Summaries = new SummaryService(new FakeProvider(client), messages, summaries, metrics, Logger),
            SummaryStore = summaries,
            Personas = new DefaultPersonaStore(_db, new Persona("小衣", "【形象】猫耳少女。")),
            Metrics = metrics,
            Events = new EventBus(Logger),
            PermissionGate = new PermissionGate(),
            Policy = new ExecutionPolicy(settingsStore, ToolCatalog.All, Logger),
            Roles = new OwnerRoles(),
            Workspace = new WorkspacePathResolver(_workspaceRoot),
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

    // ── fakes ──

    /// <summary>无论问几次都只回同一段文本（本组不验模型，只验代发分支）。</summary>
    private sealed class FixedTextClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, text)]));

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
