using Serilog;
using ZipperAIQQ.Agent;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Storage.Messages;

namespace ZipperAIQQ.Server.Commands;

/// <summary>
/// 命令解析与执行（FR-9）。
/// </summary>
/// <remarks>
/// <para>
/// <b>匹配优先于模型（9.1）</b>：<c>/</c> 开头且命中命令 → 执行并回复，**不进 agent**。
/// </para>
/// <para>
/// <b>未命中按普通消息（9.2）</b>：<c>/foo</c> 不是命令时，原样交给模型，用户无感知。
/// </para>
/// <para>
/// <b>响应单独标注（9.4）</b>：命令响应以 <c>Direction=2</c> 落库，
/// 恢复历史时标成「[命令结果]」（user 侧），不会被当成 AI 自己说过的话。
/// </para>
/// <para>
/// <b>降级链（G8 / P0-2 修）</b>：图片只是**排版手段**，不是命令的语义。
/// 所以发送顺序是「按通道能力选形态 → 出图失败换文本 → 文本也发不出去就说清原因」，
/// 每一层都不许静默 —— 旧实现把 <c>ReplyAsync</c> 留在 <c>try/catch</c> 之外，
/// 官方通道抛一个 <c>ContentInvalidException</c> 就被外层吞成一条 Error 日志，用户零反馈。
/// </para>
/// </remarks>
public sealed class CommandRouter
{
    private readonly IReadOnlyDictionary<string, ICommand> _commands;
    private readonly IMessageChannel _channel;
    private readonly IMessageStore _store;
    private readonly IChatAgentPool _agents;
    private readonly IExecutionPolicy _policy;
    private readonly ILogger _logger;

    public CommandRouter(
        IEnumerable<ICommand> commands,
        IMessageChannel channel,
        IMessageStore store,
        IChatAgentPool agents,
        IExecutionPolicy policy,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(logger);

        _commands = commands.ToDictionary(c => c.Name.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
        _channel = channel;
        _store = store;
        _agents = agents;
        _policy = policy;
        _logger = logger;
    }

    /// <summary>已注册命令（供 <c>/help</c> 使用）。</summary>
    public IReadOnlyList<ICommand> Commands => _commands.Values.OrderBy(c => c.Name, StringComparer.Ordinal).ToList();

    /// <summary>解析 <c>/name args</c>；不是命令语法或命令不存在时返回 false。</summary>
    public bool TryResolve(string? text, out ICommand command, out string args)
    {
        command = null!;
        args = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.TrimStart();
        if (trimmed.Length < 2 || trimmed[0] != '/')
        {
            return false;
        }

        var body = trimmed[1..].Trim();
        if (body.Length == 0)
        {
            return false;
        }

        var separator = body.IndexOfAny([' ', '\t', '\r', '\n']);
        var name = separator < 0 ? body : body[..separator];
        args = separator < 0 ? string.Empty : body[(separator + 1)..].Trim();

        return _commands.TryGetValue(name, out command!);
    }

    /// <summary>
    /// 命中命令就执行并回复，返回 <c>true</c> 表示「已处理，不要交模型」。
    /// </summary>
    public async Task<bool> TryExecuteAsync(IncomingMessage message, Role role, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!TryResolve(message.PlainText, out var command, out var args))
        {
            return false;
        }

        var context = new CommandContext(message.Chat, message.Sender, role, BeijingTime.Now);

        string response;
        byte[]? imagePng = null;

        // #29：命令最低角色可在客户端配置；没配置时用命令自己的 MinRole
        var required = _policy.MinRole(PolicyCategory.Command, command.Name, command.MinRole);

        if (role < required)
        {
            // 命令语法已被识别，但角色不够：明确告诉用户，不回给模型瞎猜
            response = $"权限不足：`/{command.Name}` 需要 {required} 及以上角色，当前是 {role}。";
        }
        else
        {
            try
            {
                // G8 分流：能发文本就发文本。命令**本来就有**文本实现（<see cref="ICommand.ExecuteAsync"/>），
                // 之前无条件走 ExecuteWithImageAsync，等于让排版形态吃掉了文本版。
                if (command is IImageCommand imageCommand && RendersImage)
                {
                    (response, imagePng) = await imageCommand
                        .ExecuteWithImageAsync(context, args, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    response = await command.ExecuteAsync(context, args, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "命令 /{Name} 执行失败（会话 {SessionId}）", command.Name, message.Chat.SessionId);
                response = $"命令 `/{command.Name}` 执行失败：{ex.Message}";
            }
        }

        var replyText = await ReplyAsync(command, context, args, response, imagePng, ct).ConfigureAwait(false);

        // 命令交互补进**实时上下文**：否则模型要到重启后从库恢复时才"想起来"，
        // 当前会话里问"刚才那个结果是什么意思"必然会接歪。
        try
        {
            _agents.GetOrCreate(message.Chat).RememberCommand(message.PlainText, replyText ?? response);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "命令交互写入上下文失败（会话 {SessionId}）", message.Chat.SessionId);
        }

        _logger.Information(
            "命令 /{Name} 已处理（会话 {SessionId}，角色 {Role}，首选形态 {PreferredForm}）",
            command.Name,
            message.Chat.SessionId,
            role,
            imagePng is { Length: > 0 } ? "image" : "text");

        return true;
    }

    /// <summary>
    /// 本通道能不能渲染 markdown（<see cref="ChannelCapabilities.Markdown"/>）。
    /// </summary>
    /// <remarks>
    /// 判据只看能力位，不看平台名（接缝 B）。为真时命令正文发 <see cref="MarkdownSegment"/>；
    /// 为假时发 <see cref="TextSegment"/>（原样文本，星号难看但内容齐全）。
    /// </remarks>
    private bool UsesMarkdown => _channel.Capabilities.HasFlag(ChannelCapabilities.Markdown);

    /// <summary>
    /// 本通道上"命令结果"该不该渲成图：只有"吃图片、但吃不了富文本"时才渲。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 判据来自 <see cref="ChannelCapabilities"/>，不是硬编码平台名（接缝 B）：
    /// 声明了 <see cref="ChannelCapabilities.Markdown"/> 的通道（QQ 官方 <c>msg_type=2</c>）
    /// 本来就吃得了成排的文本，而它**不收 base64 图片**（只认公网 URL 转存），
    /// 于是"渲一张图发过去"在那边是必抛异常的路径；NapCat 没有 markdown，
    /// 图片才是两端都排得整齐的形态，所以那边维持渲图。
    /// </para>
    /// <para>
    /// ⚠️ 复合通道的 <c>Capabilities</c> 是**各子通道的并集**（<c>CompositeMessageChannel</c>），
    /// 所以这条判据依赖「QQ 的两条实现互斥」这个前提 —— 组装处已按 <c>qq.driver</c> 二选一，
    /// 官方与 NapCat 不会同时在复合通道里。将来真要并存，得改成"按 ChatRef.Platform 取能力"。
    /// </para>
    /// </remarks>
    private bool RendersImage =>
        _channel.Capabilities.HasFlag(ChannelCapabilities.Image)
        && !_channel.Capabilities.HasFlag(ChannelCapabilities.Markdown);

    /// <summary>发出去 + 以「命令响应」身份落库（Direction=2）。</summary>
    /// <remarks>
    /// <para>
    /// 带图片时**只发图片**（用户要求：图文混在一条里排版会乱）；落库时把图记成
    /// <c>[图片]</c> 占位，历史里仍能看到"这条命令发过图"。
    /// </para>
    /// <para>
    /// <b>降级链</b>：出图失败 → 换成该命令的**文本版**（附一句"图片发不出去"的原话）；
    /// 纯文本也发不出去 → 再发一条只说原因的话。一次重试是刻意的上限：
    /// 通道真坏了，重试只是把日志刷满。
    /// </para>
    /// </remarks>
    /// <returns>真正发出去的文本（图片路径成功时为 <c>null</c> —— 没发文本）；一条都没发出为 <c>null</c>。</returns>
    private async Task<string?> ReplyAsync(
        ICommand command,
        CommandContext context,
        string args,
        string text,
        byte[]? imagePng,
        CancellationToken ct)
    {
        var chat = context.Chat;

        if (imagePng is { Length: > 0 })
        {
            // 只发图片（用户要求：图文混在一条里排版会乱）
            var outgoing = new OutgoingMessage
            {
                Chat = chat,
                Segments = [new ImageSegment(null, $"base64://{Convert.ToBase64String(imagePng)}")],
            };

            var imageFailure = await TrySendAsync(outgoing, chat, ct).ConfigureAwait(false);
            if (imageFailure is null)
            {
                return null;
            }

            // 发图失败**不许静默**（P0-2）：命令本来就有文本实现，换成文本再发一次
            _logger.Warning(
                "命令 /{Name} 的图片没能发出（{Reason}），回落到文本版", command.Name, imageFailure);

            var fallback = await TextFallbackAsync(command, context, args, ct).ConfigureAwait(false);
            var body = string.IsNullOrWhiteSpace(fallback)
                ? $"命令 `/{command.Name}` 的图片没能发出去（{imageFailure}），也没有可用的文本版。"
                : $"（图片发送失败：{imageFailure}。以下是文本版）\n{fallback}";

            var fallbackFailure = await SendTextAsync(chat, body, ct).ConfigureAwait(false);
            if (fallbackFailure is not null)
            {
                _logger.Error(
                    "命令 /{Name} 的文本兜底也没能发出（{Reason}）", command.Name, fallbackFailure);
                return null;
            }

            return body;
        }

        var textFailure = await SendTextAsync(chat, text, ct).ConfigureAwait(false);
        if (textFailure is null)
        {
            return text;
        }

        // 连纯文本都发不出去：把「已执行 + 可读原因」告诉用户，别让 /status 像没被打过一样
        var notice = $"命令 `/{command.Name}` 已执行，但结果没能发出去：{textFailure}";
        _logger.Warning(
            "命令 /{Name} 的结果发送失败（{Reason}），改为投递可读失败说明", command.Name, textFailure);

        var noticeFailure = await SendTextAsync(chat, notice, ct).ConfigureAwait(false);
        if (noticeFailure is not null)
        {
            _logger.Error("命令 /{Name} 的失败说明也没能发出去（{Reason}）", command.Name, noticeFailure);
            return null;
        }

        return notice;
    }

    /// <summary>
    /// 发一段文本（含落库）。**有 markdown 能力的通道发 <see cref="MarkdownSegment"/>**。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 命令正文本来就带 markdown 记号（<c>**状态**</c>、反引号），而官方通道只有
    /// <c>msg_type=2</c> 才渲染 —— 以前这里一律发 <see cref="TextSegment"/>，
    /// 用户看到的是字面星号（B0 实测 + 复检 P2）。
    /// </para>
    /// <para>
    /// ⚠️ 落库仍存**纯文本段**：<c>Messages.PlainText</c> 列与历史回放
    /// （<c>ChatAgent.RenderSegments</c>）都只认 <see cref="TextSegment"/>，
    /// 直接把 markdown 段写进库会让「[命令结果]」在历史里变成空白。
    /// </para>
    /// </remarks>
    /// <returns>成功 <c>null</c>；失败为**可读原因**。</returns>
    private Task<string?> SendTextAsync(ChatRef chat, string text, CancellationToken ct) =>
        TrySendAsync(
            new OutgoingMessage
            {
                Chat = chat,
                Segments =
                [
                    UsesMarkdown
                        ? new MarkdownSegment(text)
                        : new TextSegment(text),
                ],
            },
            chat,
            ct,
            storedSegments: [new TextSegment(text)]);

    /// <summary>
    /// 发出去 + 落库。**不把发送异常抛给调用方**：命令的回复发不出去时，
    /// 用户至少该收到一句人能看懂的话，而不是什么都没有。
    /// </summary>
    /// <param name="outgoing">真正发出去的报文。</param>
    /// <param name="chat">会话。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="storedSegments">
    /// 落库时用的段落（<c>null</c> = 与发出去的一致）。
    /// 存在的唯一理由：markdown 段能发不能存（见 <see cref="SendTextAsync"/> 的 remarks）。
    /// </param>
    /// <returns>成功 <c>null</c>；失败为该失败的**可读原因**。</returns>
    private async Task<string?> TrySendAsync(
        OutgoingMessage outgoing,
        ChatRef chat,
        CancellationToken ct,
        IReadOnlyList<MessageSegment>? storedSegments = null)
    {
        try
        {
            await _channel.SendAsync(outgoing, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // 服务在停：不是"发送失败"，也不必再试
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "命令响应发送失败（会话 {SessionId}）", chat.SessionId);
            return DescribeFailure(ex);
        }

        try
        {
            var record = storedSegments is null
                ? outgoing
                : outgoing with { Segments = storedSegments };

            await _store.AppendCommandAsync(record, "system", BeijingTime.Now, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 已经发出去了，落库失败不改变事实
            _logger.Warning(ex, "命令响应落库失败（会话 {SessionId}）", chat.SessionId);
        }

        return null;
    }

    /// <summary>图片路径失败时取该命令的**文本版**（<see cref="ICommand.ExecuteAsync"/>）。</summary>
    /// <remarks>取不到就返回空串 —— 调用方据此改说"也没有可用的文本版"，而不是把异常再抛一圈。</remarks>
    private async Task<string> TextFallbackAsync(
        ICommand command, CommandContext context, string args, CancellationToken ct)
    {
        try
        {
            return await command.ExecuteAsync(context, args, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "命令 /{Name} 的文本兜底也失败了", command.Name);
            return string.Empty;
        }
    }

    /// <summary>
    /// 把发送异常翻成一句**用户能看懂**的原因。
    /// </summary>
    /// <remarks>
    /// 分类而不直接抄 <c>ex.Message</c> 的唯一理由：通道异常的消息是写给排障的人看的
    /// （"图片缺少可上传的公网 URL…"），用户看到的是"命令坏了"；但也不能吞成"发送失败"三个字 ——
    /// 那等于把唯一的线索也拿走。所以"人话类别 + 原始原因"一起给。
    /// </remarks>
    private static string DescribeFailure(Exception ex) => ex switch
    {
        ChannelUnavailableException => $"通道当前不可用（{ex.Message}）",
        TargetInvalidException => $"会话目标无效（{ex.Message}）",
        ContentInvalidException => $"内容不被该通道接受（{ex.Message}）",
        ChannelSendFailedException => ex.Message,
        _ => $"{ex.GetType().Name}：{ex.Message}",
    };
}
