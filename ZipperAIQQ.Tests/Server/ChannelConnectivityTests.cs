using System.Text.Json;
using Microsoft.Extensions.AI;
using Serilog;
using ZipperAIQQ.Agent.Llm;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Server.Api;
using ZipperAIQQ.Server.Api.Handlers;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Schedules;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// B7 ①：<c>getStatus.channelConnected</c>（与同源的 WS <c>qq.state</c> 帧）必须反映
/// **当前生效通道**的连通性，而不是那个"谁也不连"的历史连接。
/// </summary>
/// <remarks>
/// <para>
/// 修之前这两个消费点读的是容器里 <c>IClientTransport</c> 单例：B6 之后没有通道拥有它，
/// <c>IsConnected</c> 恒为 <c>false</c> —— 通道明明连着，状态页写"未连接"。
/// 这组用例把口径钉在 <c>IRecoverableChannel.IsConnected</c> 上，并且**钉住"只看当前生效通道"**：
/// 抖音连着、QQ 断了，也不能报 <c>true</c>。
/// </para>
/// <para>
/// WS <c>qq.state</c> 帧本身没有 host 级用例（本仓库既有的 HTTP/WS 端点都没有，见
/// <c>ApiBoundaryTests</c> 只测分发层）—— 但它取的**唯一**事实来源就是
/// <see cref="ChannelConnectivity.IsConnected"/>，所以这里测的是那份共同逻辑。
/// </para>
/// </remarks>
public sealed class ChannelConnectivityTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly string _dbPath;
    private readonly SqliteDatabase _db;
    private readonly SqliteMessageStore _messages;
    private readonly SqliteScheduleStore _schedules;

    public ChannelConnectivityTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-channelstate-{Guid.NewGuid():N}.db");
        _db = new SqliteDatabase($"Data Source={_dbPath}", Logger);
        _messages = new SqliteMessageStore(_db);
        _schedules = new SqliteScheduleStore(_db);
    }

    public Task InitializeAsync() =>
        new DatabaseInitializer($"Data Source={_dbPath}", Logger).InitializeAsync();

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Channel_connected_follows_the_active_channel()
    {
        // 当前生效通道（主平台 qqbot）连着 → 顶层的 channelConnected 必须是 true
        var json = await RunAsync(new FakePrimaryChannel("qqbot"), qqbot: true, douyin: false);

        Assert.True(json.GetProperty("channelConnected").GetBoolean());
    }

    [Fact]
    public async Task Channel_connected_ignores_channels_that_are_not_the_active_one()
    {
        // 抖音连着、QQ 官方通道断着 → 仍然是 false。
        // 这条防的是"顺手写成 Any(IsConnected)"：那样状态页会把"抖音通了"当成"QQ 通了"。
        var json = await RunAsync(new FakePrimaryChannel("qqbot"), qqbot: false, douyin: true);

        Assert.False(json.GetProperty("channelConnected").GetBoolean());
    }

    [Fact]
    public async Task Channel_connected_is_false_when_the_active_channel_is_not_registered()
    {
        // 通道没注册 = 没接入（不是断线），给 false 而不是抛
        var json = await RunAsync(new FakePrimaryChannel("qqbot"), qqbot: null, douyin: true);

        Assert.False(json.GetProperty("channelConnected").GetBoolean());

        // 但 channels[] 仍照实列出现有通道，两块数据各说各的（不互相污染）
        var channels = json.GetProperty("channels");
        Assert.Equal(1, channels.GetArrayLength());
        Assert.Equal("douyin", channels[0].GetProperty("platform").GetString());
    }

    [Fact]
    public async Task Per_channel_snapshot_still_matches_each_channel()
    {
        // per-channel 那块本来就在读 IRecoverableChannel，这条是"没被顺手改坏"的回归网
        var json = await RunAsync(new FakePrimaryChannel("qqbot"), qqbot: true, douyin: false);

        var channels = json.GetProperty("channels");
        Assert.Equal(2, channels.GetArrayLength());

        var qqbot = channels.EnumerateArray().Single(c => c.GetProperty("platform").GetString() == "qqbot");
        Assert.True(qqbot.GetProperty("connected").GetBoolean());

        var douyin = channels.EnumerateArray().Single(c => c.GetProperty("platform").GetString() == "douyin");
        Assert.False(douyin.GetProperty("connected").GetBoolean());
    }

    // ── WS qq.state 帧的数据来源（与上面同一个口径）──

    [Fact]
    public void Connectivity_helper_matches_platform_case_insensitively()
    {
        IRecoverableChannel[] channels = [new FakeRecoverable("qqbot", connected: true)];

        Assert.True(ChannelConnectivity.IsConnected("qqbot", channels));

        // 平台码大小写不该改变结论（服务端各处规范化口径一致，这里别自己开一套）
        Assert.True(ChannelConnectivity.IsConnected("QqBot", channels));
    }

    [Fact]
    public void Connectivity_helper_gives_false_for_an_absent_platform()
    {
        IRecoverableChannel[] channels = [new FakeRecoverable("douyin", connected: true)];

        // 没这个平台 = 没接入。**不能**退化成"任意一条连着就算连着"
        Assert.False(ChannelConnectivity.IsConnected("qqbot", channels));

        // 空表同理（通道一个都没注册时，服务仍要能回答"没连"）
        Assert.False(ChannelConnectivity.IsConnected("qqbot", []));
    }

    // ── 组装 ──

    private async Task<JsonElement> RunAsync(
        IMessageChannel primary, bool? qqbot, bool douyin)
    {
        var channels = new List<IRecoverableChannel>();
        if (qqbot is not null)
        {
            channels.Add(new FakeRecoverable("qqbot", qqbot.Value));
        }

        channels.Add(new FakeRecoverable("douyin", douyin));

        var action = new GetStatusAction(
            primary,
            _messages,
            _schedules,
            new ServerOptions
            {
                // 必填项只是为了让 ServerOptions 能构造（本用例不碰它们）
                NapCatWebSocketUrl = "ws://127.0.0.1:1",
                LlmApiKey = "test",
                LlmBaseUrl = "https://api.example",
                LlmModel = "deepseek-chat",
                HttpAddress = "127.0.0.1:5180",
            },
            new FakeClients(),
            new ChannelHealthRegistry(new ChannelReliabilityOptions()),
            channels);

        var data = await action.HandleAsync(default, CancellationToken.None);
        var text = JsonSerializer.Serialize(data, WebJson);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>复合通道的替身：只提供 <see cref="Platform"/>（= 主平台）。</summary>
    private sealed class FakePrimaryChannel(string platform) : IMessageChannel
    {
        public string Platform => platform;

        public event Action<string>? SelfIdChanged
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ChannelCapabilities Capabilities => ChannelCapabilities.None;

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        public Task SendAsync(OutgoingMessage message, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeRecoverable(string platform, bool connected) : IRecoverableChannel
    {
        public string Platform => platform;

        public bool IsConnected => connected;

        public Task<bool> TryRecoverAsync(CancellationToken ct) => Task.FromResult(connected);
    }

    private sealed class FakeClients : IChatClientProvider
    {
        public bool HasClient => false;

        public IChatClient Current => throw new NotSupportedException();

        public string? CurrentModel => "deepseek-flash";

        public Task<bool> ReloadAsync(CancellationToken ct = default) => Task.FromResult(true);
    }
}
