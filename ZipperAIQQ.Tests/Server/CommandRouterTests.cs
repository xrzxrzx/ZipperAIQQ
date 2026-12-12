using System.Runtime.CompilerServices;
using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Commands;
using ZipperAIQQ.Storage.Messages;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// <c>CommandRouter</c> 的发送分流与降级链（P0-2）。
/// </summary>
/// <remarks>
/// <para>
/// 实际缺陷：<c>/status</c> / <c>/help</c> 都是 <see cref="IImageCommand"/>，路由**无条件**走
/// <c>ExecuteWithImageAsync</c> 并用 <c>new ImageSegment(null, "base64://…")</c> 发图。
/// 官方通道只接受"公网 URL 转存"，读到 <c>Url</c> 为 null 直接抛
/// <see cref="ContentInvalidException"/>；而那一行 <c>ReplyAsync</c> 又在 <c>try/catch</c> **之外**，
/// 异常冒到消息路由被吞成一条 Error 日志 —— 用户打 <c>/status</c> 什么也收不到。
/// </para>
/// <para>
/// 所以这里钉四条：① markdown 能力的通道发**文本**、不发图；② 没有 markdown 能力才渲图；
/// ③ 发送抛异常时用户收到**可读的失败说明**（不是静默）；④ 出图失败回落到**文本版**。
/// </para>
/// </remarks>
public sealed class CommandRouterTests
{
    // ══════════════════════════ 替身 ══════════════════════════

    /// <summary>记下每次发送尝试（含失败的）；可按序号注入失败。</summary>
    private sealed class ScriptedChannel : IMessageChannel
    {
        private readonly Func<OutgoingMessage, int, Exception?>? _fail;

        public ScriptedChannel(
            ChannelCapabilities capabilities,
            Func<OutgoingMessage, int, Exception?>? fail = null)
        {
            Capabilities = capabilities;
            _fail = fail;
        }

        public ChannelCapabilities Capabilities { get; }

        public List<OutgoingMessage> Attempts { get; } = [];

        public string Platform => "qqbot";

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SendAsync(OutgoingMessage message, CancellationToken ct)
        {
            var index = Attempts.Count;
            Attempts.Add(message);

            var failure = _fail?.Invoke(message, index);
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>只关心 <c>AppendCommandAsync</c>（落库侧另有用例），其余成员本类用不到。</summary>
    private sealed class RecordingStore : IMessageStore
    {
        public List<OutgoingMessage> Commands { get; } = [];

        public Task<long> AppendCommandAsync(
            OutgoingMessage message, string senderUserId, DateTimeOffset sentAt, CancellationToken ct = default)
        {
            Commands.Add(message);
            return Task.FromResult(1L);
        }

        public Task<long> CountAsync(string sessionId, CancellationToken ct = default) => Task.FromResult(0L);

        public Task<long> AppendAsync(IncomingMessage message, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<long> AppendOutgoingAsync(
            OutgoingMessage message, string senderUserId, DateTimeOffset sentAt, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetRecentAsync(
            string sessionId, int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetRangeAsync(
            string sessionId, DateTimeOffset? from, DateTimeOffset? to, int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> GetByIdsAsync(
            string sessionId, IReadOnlyList<long> ids, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StoredMessage?> FindByMessageIdAsync(
            string sessionId, string messageId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> SearchAsync(
            string sessionId, string keyword, int limit, DateTimeOffset? from, DateTimeOffset? to,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<StoredMessage>> SearchAcrossSessionsAsync(
            string keyword, int limit, string? platform, string? sessionId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(
            int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> PurgeAsync(string sessionId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeAgent : IChatAgent
    {
        public List<(string User, string Response)> Remembered { get; } = [];

        public string SessionId => "qqbot:p1";

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public void ResetHistory()
        {
        }

        public void RememberCommand(string userMessage, string commandResponse) =>
            Remembered.Add((userMessage, commandResponse));
    }

    private sealed class FakePool : IChatAgentPool
    {
        public FakeAgent Agent { get; } = new();

        public int LoadedCount => 1;

        public IChatAgent GetOrCreate(ChatRef chat) => Agent;
    }

    private sealed class FakePolicy : IExecutionPolicy
    {
        public IReadOnlyList<PolicyItem> Catalog => [];

        public bool IsEnabled(PolicyCategory category, string key, bool fallback = true) => fallback;

        public Role MinRole(PolicyCategory category, string key, Role fallback) => fallback;

        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>
    /// 照抄 <c>/status</c> 的脾气：出图版**只给图片、不给文字**。
    /// </summary>
    /// <remarks>
    /// 这一点必须照抄 —— 旧实现正是靠"图里信息齐全"把文本版挤掉了；如果替身在这里返回一句说明文字，
    /// 「markdown 通道收不到内容」这个缺陷在测试里就复现不出来。
    /// </remarks>
    private sealed class StatusLikeCommand : ICommand, IImageCommand
    {
        public int ImageCalls { get; private set; }

        public int TextCalls { get; private set; }

        public string Name => "status";

        public string Description => "状态（发统计图）";

        public Role MinRole => Role.Normal;

        public Task<string> ExecuteAsync(CommandContext context, string args, CancellationToken ct = default)
        {
            TextCalls++;
            return Task.FromResult("**状态** · 模型 deepseek-chat · 本会话 7 条消息");
        }

        public Task<(string Text, byte[]? Png)> ExecuteWithImageAsync(
            CommandContext context, string args, CancellationToken ct = default)
        {
            ImageCalls++;
            return Task.FromResult<(string, byte[]?)>((string.Empty, [0x89, 0x50, 0x4E, 0x47]));
        }
    }

    // ══════════════════════════ 帮手 ══════════════════════════

    private static CommandRouter Router(
        ScriptedChannel channel,
        ICommand command,
        RecordingStore? store = null,
        FakePool? pool = null) =>
        new(
            [command],
            channel,
            store ?? new RecordingStore(),
            pool ?? new FakePool(),
            new FakePolicy(),
            new LoggerConfiguration().CreateLogger());

    private static IncomingMessage Message(string text = "/status") => new()
    {
        Chat = new ChatRef { Platform = "qqbot", Type = ChatType.Private, Id = "1" },
        Sender = new SenderInfo { UserId = "1", Nickname = "主人" },
        Segments = [new TextSegment(text)],
        OccurredAt = DateTimeOffset.UnixEpoch,
    };

    /// <summary>取一条出站消息里所有"文本类"段的文字（纯文本 + markdown 段的源码）。</summary>
    /// <remarks>
    /// markdown 段的正文也是文本：只取 <see cref="TextSegment"/> 的话，
    /// 「有 markdown 能力就发 markdown 段」这条改动会在这里被读成"什么都没发"。
    /// </remarks>
    private static IEnumerable<string> TextsOf(OutgoingMessage message) =>
        message.Segments
            .Select(segment => segment switch
            {
                TextSegment text => text.Text,
                MarkdownSegment markdown => markdown.Text,
                _ => null,
            })
            .Where(text => text is not null)
            .Select(text => text!);

    // ══════════════════════════ 用例 ══════════════════════════

    [Fact]
    public async Task Markdown_channel_gets_the_text_version_and_no_image()
    {
        // 官方通道（Markdown）能成排显示文本，且不收 base64 图片 —— 这里必须走文本版
        var channel = new ScriptedChannel(ChannelCapabilities.Text | ChannelCapabilities.Image
            | ChannelCapabilities.Markdown);
        var command = new StatusLikeCommand();

        var handled = await Router(channel, command).TryExecuteAsync(Message(), Role.Normal);

        Assert.True(handled);
        var sent = Assert.Single(channel.Attempts);
        Assert.Empty(sent.Segments.OfType<ImageSegment>());
        Assert.Contains("deepseek-chat", string.Concat(TextsOf(sent)));

        // G8：发的是 **markdown 段**（不是纯文本段）—— 只有 markdown 段里 `**状态**` 才会被渲染，
        // 发纯文本用户只会看到两个星号（B0 实测 + 复检 P2）。
        var markdown = Assert.Single(sent.Segments.OfType<MarkdownSegment>());
        Assert.Empty(sent.Segments.OfType<TextSegment>());
        Assert.Contains("**状态**", markdown.Text, StringComparison.Ordinal);

        // 文本版被真的走了一次，出图版一次都没走
        Assert.Equal(1, command.TextCalls);
        Assert.Equal(0, command.ImageCalls);
    }

    [Fact]
    public async Task Markdown_response_is_recorded_as_plain_text_so_history_keeps_the_body()
    {
        // 落库必须存 TextSegment：Messages.PlainText 列与历史回放（ChatAgent.RenderSegments）
        // 都只认文本段，把 markdown 段直接写进库会让「[命令结果]」在历史里变成空白。
        var channel = new ScriptedChannel(
            ChannelCapabilities.Text | ChannelCapabilities.Image | ChannelCapabilities.Markdown);
        var store = new RecordingStore();

        await Router(channel, new StatusLikeCommand(), store).TryExecuteAsync(Message(), Role.Normal);

        var recorded = Assert.Single(store.Commands);
        var text = Assert.Single(recorded.Segments.OfType<TextSegment>());
        Assert.Empty(recorded.Segments.OfType<MarkdownSegment>());
        Assert.Contains("deepseek-chat", text.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Channel_without_markdown_gets_a_plain_text_segment()
    {
        // 没有 markdown 能力的通道（NapCat / 抖音）发纯文本段：原样文本，星号难看但不丢内容
        var channel = new ScriptedChannel(ChannelCapabilities.Text);

        await Router(channel, new StatusLikeCommand()).TryExecuteAsync(Message(), Role.Normal);

        var sent = Assert.Single(channel.Attempts);
        var text = Assert.Single(sent.Segments.OfType<TextSegment>());
        Assert.Empty(sent.Segments.OfType<MarkdownSegment>());
        Assert.Contains("deepseek-chat", text.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Channel_without_markdown_still_renders_the_image()
    {
        // NapCat 那边没有 markdown，图文靠图片才排得整齐 —— 维持渲图
        var channel = new ScriptedChannel(ChannelCapabilities.Text | ChannelCapabilities.Image);
        var command = new StatusLikeCommand();

        await Router(channel, command).TryExecuteAsync(Message(), Role.Normal);

        var sent = Assert.Single(channel.Attempts);
        var image = Assert.Single(sent.Segments.OfType<ImageSegment>());

        // Url 为 null、数据在 FileId —— 这是既有约定（OneBot 的 base64:// 走 file_id）
        Assert.Null(image.Url);
        Assert.StartsWith("base64://", image.FileId, StringComparison.Ordinal);
        Assert.Equal(1, command.ImageCalls);
    }

    [Fact]
    public async Task Send_failure_reaches_the_user_as_readable_text()
    {
        // 关键回归：旧实现把 ReplyAsync 留在 try/catch 之外 → 用户零反馈、只有服务端一条 Error
        var channel = new ScriptedChannel(
            ChannelCapabilities.Text | ChannelCapabilities.Markdown,
            (_, index) => index == 0 ? new ChannelUnavailableException("qqbot", "网关未连接") : null);

        var handled = await Router(channel, new StatusLikeCommand()).TryExecuteAsync(Message(), Role.Normal);

        Assert.True(handled);
        Assert.Equal(2, channel.Attempts.Count);

        var notice = string.Concat(TextsOf(channel.Attempts[1]));
        Assert.Contains("已执行", notice);
        Assert.Contains("没能发出去", notice);
        // 可读原因：既有人话类别，也保留原始原因（不给用户一个"发送失败"三个字了事）
        Assert.Contains("通道当前不可用", notice);
        Assert.Contains("网关未连接", notice);
    }

    [Fact]
    public async Task Image_send_failure_falls_back_to_the_text_version()
    {
        // 官方通道上 base64 图必被拒（ContentInvalidException）—— 回落到文本，不静默
        var channel = new ScriptedChannel(
            ChannelCapabilities.Text | ChannelCapabilities.Image,
            (message, index) => index == 0 && message.Segments.OfType<ImageSegment>().Any()
                ? new ContentInvalidException("qqbot", "图片缺少可上传的公网 URL")
                : null);

        await Router(channel, new StatusLikeCommand()).TryExecuteAsync(Message(), Role.Normal);

        Assert.Equal(2, channel.Attempts.Count);

        var fallback = string.Concat(TextsOf(channel.Attempts[1]));
        Assert.Contains("图片发送失败", fallback);
        Assert.Contains("以下是文本版", fallback);
        Assert.Contains("deepseek-chat", fallback);   // 真的把文本版补上了，不是只说一句失败
    }

    [Fact]
    public async Task Failure_notice_is_also_recorded_so_the_next_turn_has_context()
    {
        // 命令交互要进实时上下文，否则下一轮模型不知道"刚才那条失败了"
        var channel = new ScriptedChannel(
            ChannelCapabilities.Text | ChannelCapabilities.Markdown,
            (_, index) => index == 0 ? new ChannelUnavailableException("qqbot", "网关未连接") : null);
        var pool = new FakePool();

        await Router(channel, new StatusLikeCommand(), pool: pool).TryExecuteAsync(Message(), Role.Normal);

        var remembered = Assert.Single(pool.Agent.Remembered);
        Assert.Equal("/status", remembered.User);
        Assert.Contains("没能发出去", remembered.Response);
    }
}
