using Serilog;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Reliability;

namespace ZipperAIQQ.Server.Channels;

public sealed partial class DouyinChannel
{
    // ─────────────────────────── ISendNoticeSink ───────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// 抖音的「降级」来自 sidecar 的 <c>ack.degraded</c>（引用 / @ 没还原）。
    /// 会话对不上时返回 <c>null</c>（并发发送不同会话时别把别人的降级说成本次的）。
    /// </remarks>
    public string? TakeLastDegraded(string platform, string sessionId)
    {
        if (!string.Equals(platform, PlatformName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return _lastDegraded.TryRemove(DegradedKey(sessionId), out var degraded) ? degraded : null;
    }

    /// <inheritdoc />
    public string? TakeLastDelivery(string platform, string sessionId)
    {
        if (!string.Equals(platform, PlatformName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return _lastDelivery.TryRemove(DegradedKey(sessionId), out var delivery) ? delivery : null;
    }

    /// <summary>
    /// 会话 ID 的归一化键（<c>douyin:p10086</c> / <c>douyin:g77</c> / <c>10086</c> 都落到 <c>10086</c>）。
    /// </summary>
    /// <remarks>
    /// 写入与读取**必须**用同一个键函数：一个用 <c>ChatRef.SessionId</c>、另一个用手写归一化，
    /// 就会像 2026-11-20 那次一样"存了但永远取不到"（单测当场抓到）。
    /// </remarks>
    private static string DegradedKey(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Empty;
        }

        var chatId = sessionId.StartsWith(PlatformName + ":", StringComparison.Ordinal)
            ? sessionId[(PlatformName.Length + 1)..]
            : sessionId;

        return chatId.Length > 0 && (chatId[0] == 'p' || chatId[0] == 'g') ? chatId[1..] : chatId;
    }

    // ─────────────────────────── IContactDirectory ───────────────────────────

    /// <inheritdoc />
    /// <remarks>走 <c>query.contacts</c> + <c>result</c> 配对；**取不到抛异常**，不返回空列表冒充"没有好友"。</remarks>
    public async Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default)
    {
        var result = await QueryAsync(DouyinFrameTypes.QueryContacts, "好友", ct).ConfigureAwait(false);
        return result.Contacts;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default)
    {
        var result = await QueryAsync(DouyinFrameTypes.QueryGroups, "群", ct).ConfigureAwait(false);
        return result.Groups;
    }

    /// <inheritdoc />
    /// <remarks>抖音 sidecar 只有群列表、没有单个群详情查询（设计 §3.5）。</remarks>
    public Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default) =>
        throw NotSupported("查询单个群详情");

    /// <inheritdoc />
    public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
        string groupId,
        CancellationToken ct = default) =>
        throw NotSupported("查询群成员");

    /// <inheritdoc />
    public Task SetSignatureAsync(string text, CancellationToken ct = default) =>
        throw NotSupported("修改个性签名");

    /// <inheritdoc />
    public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
        throw NotSupported("戳一戳");

    /// <inheritdoc />
    public Task<System.Text.Json.Nodes.JsonNode?> InvokeApiAsync(
        string action,
        System.Text.Json.Nodes.JsonObject? parameters,
        CancellationToken ct = default) =>
        throw NotSupported($"直接调用平台 API（{action}）");

    // ─────────────────────────── 段落降级 ───────────────────────────

    /// <summary>
    /// 把「本平台没有的富文本段」降级成纯文本段（G8：<see cref="MarkdownSegment"/>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 抖音的字幕只有纯文本 + 表情：<see cref="MarkdownSegment"/> 若不在这里降级，
    /// <see cref="DouyinProtocol.BuildOutbound"/> 的兜底分支只会拼出 <c>[不支持的消息]</c> ——
    /// 用户一个字的正文都收不到。
    /// </para>
    /// <para>
    /// 为什么降级成 <see cref="TextSegment"/> 而不是在协议层特判：文本段能顺带吃到
    /// <see cref="BuildBatches"/> 的**长度分帧**（markdown 正文常常比一条消息的上限长）。
    /// </para>
    /// </remarks>
    private static IReadOnlyList<MessageSegment> DowngradeUnsupported(
        IReadOnlyList<MessageSegment> segments)
    {
        if (!segments.Any(segment => segment is MarkdownSegment))
        {
            return segments;   // 绝大多数消息走这条：不额外分配
        }

        return segments
            .Select(segment => segment switch
            {
                MarkdownSegment markdown => (MessageSegment)new TextSegment(markdown.Text),
                _ => segment,
            })
            .ToArray();
    }

    /// <summary>
    /// 把一条消息切成若干批（每批 = 一帧 <c>outbound</c>）。
    /// </summary>
    /// <remarks>
    /// 平台单条文本上限 <see cref="DouyinOptions.MaxTextLength"/>：超了不是"截断"，而是**分帧发**，
    /// 否则用户只会看到前一半。非文本段按原顺序留在各自批次里。
    /// </remarks>
    private static List<IReadOnlyList<MessageSegment>> BuildBatches(
        IReadOnlyList<MessageSegment> segments,
        int maxTextLength)
    {
        var limit = maxTextLength > 0 ? maxTextLength : int.MaxValue;
        var batches = new List<IReadOnlyList<MessageSegment>>();
        var current = new List<MessageSegment>();
        var currentLength = 0;

        void Flush()
        {
            if (current.Count == 0)
            {
                return;
            }

            batches.Add(current.ToArray());
            current.Clear();
            currentLength = 0;
        }

        foreach (var segment in segments)
        {
            if (segment is ReplySegment)
            {
                // 引用走帧级 replyTo，不进 segments
                continue;
            }

            if (segment is TextSegment text)
            {
                foreach (var chunk in DouyinProtocol.SplitText(text.Text, limit))
                {
                    if (currentLength > 0 && currentLength + chunk.Length > limit)
                    {
                        Flush();
                    }

                    current.Add(new TextSegment(chunk));
                    currentLength += chunk.Length;
                }

                continue;
            }

            current.Add(segment);
        }

        Flush();
        return batches;
    }

    // ─────────────────────────── 内部工具 ───────────────────────────

    /// <summary>当前是否已连上 sidecar（供恢复循环判断）。</summary>
    bool IRecoverableChannel.IsConnected => IsConnected;

    /// <summary>
    /// 抖音的「恢复」是**空操作**：服务端没有出站连接，连接由 sidecar 反向连入。
    /// 这里只把当前状态如实报回去，让共用的恢复循环继续按退避等待。
    /// </summary>
    Task<bool> IRecoverableChannel.TryRecoverAsync(CancellationToken ct) => Task.FromResult(IsConnected);

    private IDouyinConnection RequireConnection()
    {
        // 运行时开关先判：关掉时即使连接还在，也按"未启用"回答 —— 否则会误报"未连接"，
        // 排查时让人以为 sidecar 挂了。
        if (!_options.Enabled)
        {
            throw new InvalidOperationException(
                "抖音接入已停用（客户端「第三方平台接入」里可以打开）。");
        }

        return _connection
            ?? throw new ChannelUnavailableException(
                "douyin",
                "抖音未连接：sidecar 尚未连入 /ws/channel（或已断开），无法发送。");
    }

    /// <summary>
    /// 拒掉一条连接：关掉它，并把当前连接指针清掉（如果指向它）。
    /// </summary>
    /// <remarks>
    /// 不清指针的话，`SendAsync` 会继续往这条"已被拒绝"的连接上发，
    /// 用户看到的是"发送超时"而不是"底座配错了"，排查方向直接跑偏。
    /// </remarks>
    private async Task RejectConnectionAsync(IDouyinConnection connection)
    {
        if (ReferenceEquals(Volatile.Read(ref _connection), connection))
        {
            _connection = null;
            // 状态位跟着清：否则状态页会一直显示上一任的 driver / 页面体征，
            // 与实际（此刻没连上）不一致 —— 这种"看起来还活着"的假象最耽误排查。
            _driver = null;
            _browserState = null;
        }

        await CloseQuietlyAsync(connection, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task CloseQuietlyAsync(IDouyinConnection connection, CancellationToken ct)
    {
        try
        {
            await connection.CloseAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "关闭抖音连接时出错（忽略）");
        }
    }

    /// <summary>等接收循环退出，有上限；超时只记日志，不能挂住调用方。</summary>
    private async Task WaitForExitAsync(Task? loop)
    {
        if (loop is null)
        {
            return;
        }

        try
        {
            await loop.WaitAsync(ReceiveLoopExitTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.Debug("抖音旧接收循环未在 {Seconds}s 内退出（忽略）", ReceiveLoopExitTimeout.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            // 被取消 = 正常退出路径
        }
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("N");

    /// <summary>刷新「最后收到帧」的时刻（UTC）。</summary>
    private void TouchLastFrame() =>
        Interlocked.Exchange(ref _lastFrameAtTicks, DateTimeOffset.UtcNow.Ticks);

    /// <summary>
    /// 这个帧类型是不是**只证明链路**（sidecar 进程活着），不能证明浏览器 / 页面活着。
    /// </summary>
    private static bool IsLinkKeepAlive(string frameType) =>
        string.Equals(frameType, DouyinFrameTypes.Ping, StringComparison.Ordinal)
        || string.Equals(frameType, DouyinFrameTypes.Pong, StringComparison.Ordinal);

    private static NotSupportedException NotSupported(string action) =>
        new($"抖音通道不支持{action}：第一版只做文本 / 图片 / @ / 引用（设计 §1.2）。");
}
