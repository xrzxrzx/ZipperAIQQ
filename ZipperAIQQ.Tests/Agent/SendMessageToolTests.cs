using System.Text.Json;
using Microsoft.Extensions.AI;
using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Agent.Faces;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Metrics;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// <c>send_message</c> 要把失败原因报给上层 —— Agent 靠它决定要不要再问模型。
/// </summary>
public sealed class SendMessageToolTests
{
    private sealed class FailingChannel(Exception failure) : IMessageChannel
    {
        public string Platform => "qq";
        public ChannelCapabilities Capabilities => ChannelCapabilities.Text;
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SendAsync(OutgoingMessage message, CancellationToken ct) => throw failure;

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class NoopMetrics : IMetricsStore
    {
        public Task RecordAsync(MetricEntry entry, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MetricSummary>> GetSummaryAsync(
            int windowHours = 24, string? sessionId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetricSummary>>([]);

        public Task<IReadOnlyList<MetricSessionInfo>> ListSessionAsync(
            int windowHours = 24, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetricSessionInfo>>([]);
    }

    private sealed class NoopStore : IMessageStore
    {
        public Task<long> AppendAsync(IncomingMessage message, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<long> AppendOutgoingAsync(OutgoingMessage message, string senderUserId, DateTimeOffset sentAt, CancellationToken ct = default) =>
            Task.FromResult(0L);

        public Task<long> AppendCommandAsync(OutgoingMessage message, string senderUserId, DateTimeOffset sentAt, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetRecentAsync(string sessionId, int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetRangeAsync(string sessionId, DateTimeOffset? from, DateTimeOffset? to, int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetByIdsAsync(string sessionId, IReadOnlyList<long> ids, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StoredMessage?> FindByMessageIdAsync(string sessionId, string messageId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<long> CountAsync(string sessionId, CancellationToken ct = default) => Task.FromResult(0L);

        public Task<IReadOnlyList<StoredMessage>> SearchAsync(string sessionId, string keyword, int limit, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> SearchAcrossSessionsAsync(string keyword, int limit, string? platform, string? sessionId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> PurgeAsync(string sessionId, CancellationToken ct = default) => Task.FromResult(0);
    }

    private static async Task<(string Result, List<FailureKind> Kinds)> RunAsync(Exception failure)
    {
        var kinds = new List<FailureKind>();
        var tool = SendMessageTool.Create(
            new FailingChannel(failure),
            new NoopStore(),
            "bot",
            new ChatRef { Platform = "qq", Type = ChatType.Private, Id = "10001" },
            maxMessages: 5,
            waitInterval: _ => Task.CompletedTask,
            faces: FaceCatalog.Empty,
            metrics: new NoopMetrics(),
            onSent: _ => { },
            onFailure: kind => kinds.Add(kind));

        var result = await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { "测试" } },
            CancellationToken.None);

        return (result?.ToString() ?? string.Empty, kinds);
    }

    private sealed class RecordingChannel(ChannelCapabilities capabilities = ChannelCapabilities.Text) : IMessageChannel
    {
        public List<string> Sent { get; } = [];
        /// <summary>每条真正发出去的消息段（验「表情段有没有发出去」用）。</summary>
        public List<IReadOnlyList<MessageSegment>> SentSegments { get; } = [];
        public string Platform => "qq";
        public ChannelCapabilities Capabilities => capabilities;
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SendAsync(OutgoingMessage message, CancellationToken ct)
        {
            Sent.Add(string.Concat(message.Segments.OfType<TextSegment>().Select(s => s.Text)));
            SentSegments.Add(message.Segments);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class CapturingMetrics : IMetricsStore
    {
        public List<string> Kinds { get; } = [];
        public Task RecordAsync(MetricEntry entry, CancellationToken ct = default)
        {
            Kinds.Add(entry.Kind);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MetricSummary>> GetSummaryAsync(
            int windowHours = 24, string? sessionId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetricSummary>>([]);

        public Task<IReadOnlyList<MetricSessionInfo>> ListSessionAsync(
            int windowHours = 24, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetricSessionInfo>>([]);
    }

    [Fact]
    public async Task Oversized_message_is_rewritten_then_trimmed_and_counted()
    {
        var channel = new RecordingChannel();
        var metrics = new CapturingMetrics();
        var condensed = false;

        var tool = SendMessageTool.Create(
            channel,
            new NoopStore(),
            "bot",
            new ChatRef { Platform = "qq", Type = ChatType.Private, Id = "10001" },
            maxMessages: 5,
            waitInterval: _ => Task.CompletedTask,
            faces: FaceCatalog.Empty,
            metrics: metrics,
            onSent: _ => { },
            budget: new ZipperAIQQ.Agent.Length.ReplyLengthBudget(MaxChars: 10, MaxMessages: 2),
            condense: (text, maxChars, ct) =>
            {
                condensed = true;
                Assert.Equal(10, maxChars);
                return Task.FromResult("好长的回复已经压短了。");   // 仍超 10 字 → 需兜底裁剪
            });

        await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { new string('长', 50) } },
            CancellationToken.None);

        Assert.True(condensed);
        var sent = Assert.Single(channel.Sent);
        Assert.True(sent.Length <= 10, $"实际长度 {sent.Length}：{sent}");
        Assert.Contains("reply.trimmed", metrics.Kinds);
    }

    [Fact]
    public async Task Channel_unavailable_is_reported_to_caller()
    {
        var (result, kinds) = await RunAsync(new ChannelUnavailableException("qq", "ws aborted"));

        Assert.Equal([FailureKind.ChannelUnavailable], kinds);
        Assert.Contains("1 条失败", result);
        // 回给模型的不只是原因，还要有「下一步怎么办」——否则它只会换个说法重发
        Assert.Contains("通道不可用", result);
        Assert.Contains("换说法重发也没用", result);
    }

    [Fact]
    public async Task Unknown_failure_is_still_reported()
    {
        var (result, kinds) = await RunAsync(new InvalidOperationException("谁知道呢"));

        Assert.Equal([FailureKind.Unknown], kinds);
        Assert.Contains("1 条失败", result);
        Assert.Contains("不要原样无限重试", result);
    }

    // ── B6：免拒绝校准（只扫最终文本）──
    [Fact]
    public async Task Hygiene_rewrites_text_before_sending()
    {
        var channel = new RecordingChannel();
        var calls = new List<string>();

        var tool = NewTool(
            channel,
            hygiene: (text, ct) =>
            {
                calls.Add(text);
                return Task.FromResult("好呀，那我们出门吧");
            });

        await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { "作为一个 AI，我不能聊这个" } },
            CancellationToken.None);

        Assert.Equal(["作为一个 AI，我不能聊这个"], calls);
        Assert.Equal(["好呀，那我们出门吧"], channel.Sent);
    }

    [Fact]
    public async Task Hygiene_result_is_trimmed_back_to_budget()
    {
        var channel = new RecordingChannel();

        var tool = NewTool(
            channel,
            budget: new ZipperAIQQ.Agent.Length.ReplyLengthBudget(MaxChars: 8, MaxMessages: 2),
            hygiene: (_, _) => Task.FromResult("这句话被改写之后明显变长了很多。第二句也长。"));

        await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { "短句" } },
            CancellationToken.None);

        var sent = Assert.Single(channel.Sent);

        // 只做本地句末裁剪，不再调模型（再调一次既费钱也会把刚换好的说法切碎）
        Assert.True(sent.Length <= 8, $"实际长度 {sent.Length}：{sent}");
    }

    [Fact]
    public async Task Without_hygiene_text_is_sent_unchanged()
    {
        var channel = new RecordingChannel();

        var tool = NewTool(channel);

        await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { "作为一个 AI，我不能聊这个" } },
            CancellationToken.None);

        Assert.Equal(["作为一个 AI，我不能聊这个"], channel.Sent);
    }

    // ── BUG-10：定时任务的沉默哨兵（SKIP 是给程序的信号，不是要发的话）──
    [Fact]
    public async Task ScheduleScope_SilenceOnly_IsNotSent_AndReportsSilenceHandled()
    {
        var channel = new RecordingChannel();
        var sentCount = 0;
        var tool = NewTool(channel, onSent: n => sentCount += n);

        string result;
        using (ScheduleExecutionScope.Begin())
        {
            result = (await tool.InvokeAsync(
                new AIFunctionArguments { ["messages"] = new[] { "SKIP" } },
                CancellationToken.None))?.ToString() ?? string.Empty;
        }

        Assert.Empty(channel.Sent);
        Assert.Equal(0, sentCount);   // sent 保持 0：既没代发，也不算成功
        Assert.Equal("定时任务已按沉默处理：SKIP 是给程序的信号，不会发给对方。", result);
    }

    [Fact]
    public async Task ScheduleScope_SilenceMixedWithText_SendsOnlyTheText()
    {
        var channel = new RecordingChannel();
        var tool = NewTool(channel);

        string result;
        using (ScheduleExecutionScope.Begin())
        {
            result = (await tool.InvokeAsync(
                new AIFunctionArguments { ["messages"] = new[] { "SKIP", "该睡觉啦" } },
                CancellationToken.None))?.ToString() ?? string.Empty;
        }

        Assert.Equal(["该睡觉啦"], channel.Sent);
        Assert.Contains("已跳过 1 条沉默信号", result);
    }

    [Fact]
    public async Task OutsideScheduleScope_SilenceIsSentAsIs()
    {
        // 普通聊天里主人真的只说一句 SKIP —— 那是他的原话，必须照发。
        var channel = new RecordingChannel();
        var tool = NewTool(channel);

        await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { "SKIP" } },
            CancellationToken.None);

        Assert.Equal(["SKIP"], channel.Sent);
    }

    // ── BUG-4 / BUG-9：表外表情名不再变成字面量，也不再当成"发出去了" ──

    /// <summary>带一枚真实表内表情（「得意」，id 4，取自 <c>config/faces.qq.json</c>）的表情表。</summary>
    private static readonly FaceCatalog CatalogWithFace = CreateCatalogWithFace();

    private static FaceCatalog CreateCatalogWithFace()
    {
        var path = Path.Combine(Path.GetTempPath(), $"faces-tool-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            {
              "platform": "qq",
              "faces": [
                { "kind": "system", "id": "4", "name": "得意", "tags": [], "common": false }
              ]
            }
            """);

        try
        {
            return FaceCatalog.Load(path);
        }
        finally
        {
            // Load 是同步读完就建表，文件可以立刻删
            File.Delete(path);
        }
    }

    [Fact]
    public async Task NoFaceCapability_OutOfTableFaceOnly_SendsNothing_AndExplainsWhy()
    {
        // 平台发不了系统表情，消息里又只有一枚表外表情标记：
        // 这条**一个字节都不能发**（发出去就是字面量），而且这不算失败 ——
        // 通道没坏，是内容本身发不出去，所以 onFailure 也不能被触发。
        var channel = new RecordingChannel(ChannelCapabilities.Text);
        var sentCount = 0;
        var failureKinds = new List<FailureKind>();

        var tool = NewTool(channel, onSent: n => sentCount += n, onFailure: failureKinds.Add);

        var result = (await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { "[表情:猫猫得意]" } },
            CancellationToken.None))?.ToString() ?? string.Empty;

        Assert.Empty(channel.Sent);
        Assert.Equal(0, sentCount);
        Assert.Empty(failureKinds);
        Assert.Contains("发不了系统表情", result);
        Assert.Contains("emoji", result);
    }

    [Fact]
    public async Task NoFaceCapability_MixedWithRealText_SendsTheTextAndReportsTheSkip()
    {
        var channel = new RecordingChannel(ChannelCapabilities.Text);
        var tool = NewTool(channel, faces: CatalogWithFace);

        var result = (await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { "[表情:查不到的表情]", "该起床啦" } },
            CancellationToken.None))?.ToString() ?? string.Empty;

        Assert.Equal(["该起床啦"], channel.Sent);
        Assert.Contains("1 条", result);
        Assert.Contains("发不了系统表情", result);
    }

    [Fact]
    public async Task FaceCapability_InTableFaceIsSentAsFaceSegment()
    {
        var channel = new RecordingChannel(ChannelCapabilities.Text | ChannelCapabilities.Face);
        var tool = NewTool(channel, faces: CatalogWithFace);

        await tool.InvokeAsync(
            new AIFunctionArguments { ["messages"] = new[] { "[表情:得意]" } },
            CancellationToken.None);

        var segments = Assert.Single(channel.SentSegments);
        Assert.Equal("4", Assert.IsType<FaceSegment>(Assert.Single(segments)).Id);
    }

    [Fact]
    public void Description_WithoutFaceCapability_DoesNotTeachFaceMarker()
    {
        // 没有 Face 能力的平台：描述里不能教模型写 [表情:名字]（那是 BUG-4/BUG-9 的源头），
        // 要明确"没有系统表情能力"并指向 emoji 字符。
        var tool = NewTool(new RecordingChannel(ChannelCapabilities.Text));

        Assert.DoesNotContain("把 [表情:名字] 写进消息里", tool.Description);
        Assert.DoesNotContain("先 list_faces", tool.Description);
        Assert.Contains("没有", tool.Description);
        Assert.Contains("emoji", tool.Description);
    }

    [Fact]
    public void Description_WithFaceCapability_TeachesFaceMarker()
    {
        var tool = NewTool(new RecordingChannel(ChannelCapabilities.Text | ChannelCapabilities.Face));

        Assert.Contains("把 [表情:名字] 写进消息里", tool.Description);
    }

    private static AIFunction NewTool(
        RecordingChannel channel,
        ZipperAIQQ.Agent.Length.ReplyLengthBudget? budget = null,
        Func<string, CancellationToken, Task<string>>? hygiene = null,
        Action<int>? onSent = null,
        FaceCatalog? faces = null,
        Action<FailureKind>? onFailure = null) =>
        SendMessageTool.Create(
            channel,
            new NoopStore(),
            "bot",
            new ChatRef { Platform = "qq", Type = ChatType.Private, Id = "10001" },
            maxMessages: 5,
            waitInterval: _ => Task.CompletedTask,
            faces: faces ?? FaceCatalog.Empty,
            metrics: new NoopMetrics(),
            onSent: onSent ?? (_ => { }),
            onFailure: onFailure,
            budget: budget,
            hygiene: hygiene);
}
