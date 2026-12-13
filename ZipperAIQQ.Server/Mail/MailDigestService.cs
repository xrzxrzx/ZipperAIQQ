using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Channel.Failures;
using System.Text;
using Serilog;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Storage.Mails;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Mail;

/// <summary>一次汇总转发的结果。</summary>
/// <param name="MailCount">这一批涉及多少封邮件（0 = 本来就没有待转的）。</param>
/// <param name="Sent">是否真的发出去了。**false 时这些邮件仍是待转发状态**（下次还会试）。</param>
/// <param name="Error">没发出去的可读原因（主人未配置 / 发送失败）；成功时为 <c>null</c>。</param>
public sealed record MailDigestResult(int MailCount, bool Sent, string? Error);

/// <summary>
/// 把「摘要成功但还没转发」的邮件合并成一条，转发到主人私聊（需求决策九）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么按「库里查待转」而不是「事件里攒」</b>：进程重启、当天发送失败、
/// 汇总时刻没转出去，这些情况都得能补。待转状态放在库里（<c>MailSummaries.ForwardedAt</c>），
/// 下一轮巡检重新捞出来即可；纯内存攒批一重启就全丢。
/// </para>
/// <para>
/// <b>主人未配置 ≠ 静默丢</b>（验收标准 10）：返回 <see cref="MailDigestResult.Sent"/> = false +
/// 可读原因，且**不标记已转发** —— 配置好主人之后下一轮自动补发。
/// </para>
/// <para>
/// <b>不转发正文全文</b>：只发 时间 / 发件人 / 主题 / 摘要 / 是否需要处理
/// （设计 §2.3）。正文动辄几千字，转发等于刷屏；真要看详情去客户端看。
/// </para>
/// </remarks>
public class MailDigestService
{
    /// <summary>
    /// 汇总转发平台的**显式覆盖键**（<c>mail.forwardPlatform</c>，客户端可写、立即生效）。
    /// </summary>
    /// <remarks>
    /// <b>为什么需要这个口子</b>：B6 之后默认平台是 <c>qqbot</c>（见 <see cref="ResolveForwardPlatformAsync"/>），
    /// 但总有"想发到抖音"或"还想发到历史 <c>qq</c> 会话"这类临时需求；写死就没有回头路，
    /// 而多一个可读写一次就是几行的事。
    /// </remarks>
    public const string ForwardPlatformKey = "mail.forwardPlatform";

    /// <summary>
    /// qq 主人的**旧键**（S3-C 之前的口径）。
    /// </summary>
    /// <remarks>
    /// 保留是为了兼容既有调用与测试：读主人时 <see cref="ZipperAIQQ.Server.Access.AccessSettings"/>
    /// 会先读新键 <c>access.qq.owner</c>，空了再回退到这个旧键。
    /// </remarks>
    public const string OwnerKey = ZipperAIQQ.Server.Access.AccessKeys.LegacyOwnerKey;

    /// <summary>单批上限的兜底（调用方传再大也不至于一次刷几千行到 QQ）。</summary>
    private const int MaxBatchSize = 200;

    private readonly IRuntimeSettingsStore _settings;
    private readonly IMessageChannel _channel;
    private readonly IMailRepository _repository;
    private readonly MailOptions _options;
    private readonly MailOptionsService _mailSwitch;
    private readonly Agent.IChatAgentPool _agents;
    private readonly ILogger _logger;
    private readonly ServerOptions? _server;
    private readonly IProactiveSendGuard? _proactive;

    /// <summary>
    /// 汇总消息的"发送者"：这是系统事件，不是某个真人发的（与通知响应同一口径）。
    /// </summary>
    private static readonly SenderInfo SyntheticSender = new()
    {
        UserId = "system",
        Nickname = "邮件助手",
    };

    public MailDigestService(
        IRuntimeSettingsStore settings,
        IMessageChannel channel,
        IMailRepository repository,
        MailOptions options,
        MailOptionsService mailSwitch,
        Agent.IChatAgentPool agents,
        ILogger logger,
        ServerOptions? server = null,
        IProactiveSendGuard? proactive = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(mailSwitch);
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _channel = channel;
        _repository = repository;
        _options = options;
        _mailSwitch = mailSwitch;
        _agents = agents;
        _logger = logger;
        _server = server;
        _proactive = proactive;
    }

    /// <summary>
    /// 取一批待转邮件，合并后发到主人私聊；成功则标记已转发。
    /// </summary>
    /// <param name="maxMails">这一批最多几封（小于 1 时按 1 处理）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <remarks>
    /// **不抛异常**（取消除外）：管道每轮都会调它，抛出去只会变成"管道崩了"，
    /// 而真正该让用户看到的是"为什么没转出去"——那就在返回值里。
    /// </remarks>
    public async Task<MailDigestResult> FlushAsync(int maxMails, CancellationToken ct = default)
    {
        try
        {
            return await FlushCoreAsync(maxMails, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 停机是正常流程，不吞也不当失败
            throw;
        }
        catch (Exception ex)
        {
            // 仓储 / 设置 / 通道都可能临时抽风：这一批保持待转发，下一轮重试
            _logger.Error(ex, "邮件汇总转发失败");
            return new MailDigestResult(0, false, "汇总转发失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 重试前的等待（指数退避 1s → 2s → 4s，封顶 8s）。抽成虚方法只为单测能把等待压成 0。
    /// </summary>
    protected virtual TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(8, Math.Pow(2, attempt - 1)));

    private async Task<MailDigestResult> FlushCoreAsync(int maxMails, CancellationToken ct)
    {
        var limit = Math.Clamp(maxMails, 1, MaxBatchSize);
        var pending = await _repository.GetPendingDigestAsync(limit, ct).ConfigureAwait(false);

        // 管道每轮都会调：空转是常态，不该报错也不该刷 Warning
        if (pending.Count == 0)
        {
            return new MailDigestResult(0, false, null);
        }

        var platform = await ResolveForwardPlatformAsync(ct).ConfigureAwait(false);

        var ownerId = await ZipperAIQQ.Server.Access.AccessSettings
            .GetOwnerAsync(_settings, platform, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            // 不静默丢：不标记已转发，配好主人之后下一轮会补发（验收标准 10）
            _logger.Warning(
                "邮件汇总未转发：{Platform} 平台还没有设置主人，{Count} 封保持待转发",
                platform, pending.Count);

            return new MailDigestResult(
                pending.Count,
                false,
                $"还没有设置主人（{platform}），这封汇总没有发出去；邮件都在库里，配置主人后会自动补发。");
        }

        var text = BuildDigest(pending);
        var target = new ChatRef
        {
            // ⚠️ 用**解析出来的平台**，不是 _channel.Platform：
            // 复合通道的 Platform 是"第一个子通道"，而"主人私聊在哪个平台"是配置问题，不是路由问题。
            Platform = platform,
            Type = ChatType.Private,
            Id = ownerId.Trim(),
        };

        // B4：汇总转发也是**主动消息**（没有 msg_id）。官方平台开关关着时这里就拦掉，
        // 说清原因并保持待转发 —— 别让主人以为"邮件丢了"（验收标准 10 的原意）。
        var gate = await CheckProactiveAsync(target, ct).ConfigureAwait(false);
        if (!gate.Allowed)
        {
            _logger.Warning(
                "邮件汇总未转发（主动消息被拦）：{Reason}，{Count} 封保持待转发",
                gate.Reason, pending.Count);

            return new MailDigestResult(
                pending.Count,
                false,
                $"{gate.Reason}；汇总没有发出去，邮件都在库里，开关打开后会自动补发。");
        }

        // ── 先交给**人格 agent** 去说（用户要求：AI 总结后由人格模拟的 agent 发给主人）──
        // 为什么不让服务直接发：邮件汇总是"通知"，但主人要面对的是**这个人**。
        // 直接发一段格式化文本，语气和人设是断的；交给 agent，它会用当前人设、当前语境去说。
        //
        // 2026-10-28：改成**可选项**（客户端「汇总再经人格润色」）。关掉就直发，
        // 省一次模型调用 —— 有些用户只想要一份干净的清单，不想她"演绎"一遍。
        var handedToAgent = false;
        if (_mailSwitch.PersonaDigest)
        {
            handedToAgent = await TryHandToAgentAsync(pending, text, target, ct).ConfigureAwait(false);
        }

        if (!handedToAgent)
        {
            // 人格润色关掉 / agent 没发出去（模型判断不必发 / 调用失败）→ 直发。
            // 宁可语气平淡一次，也不能让主人收不到（验收标准 10：不静默丢）。
            if (_mailSwitch.PersonaDigest)
            {
                _logger.Warning("邮件汇总没能由人格 agent 发出，回落为直接发送（{Count} 封）", pending.Count);
            }

            var direct = await SendDirectAsync(text, target, pending.Count, ct).ConfigureAwait(false);
            if (direct is not null)
            {
                return direct;
            }
        }

        var ids = pending.Select(mail => mail.Id).ToList();
        await _repository.MarkForwardedAsync(ids, ct: ct).ConfigureAwait(false);

        _logger.Information(
            "邮件汇总已转发：{Count} 封 → {Session}（{Via}）",
            pending.Count,
            target.SessionId,
            handedToAgent ? "人格 agent" : "直发回落");

        return new MailDigestResult(pending.Count, true, null);
    }

    /// <summary>
    /// 把汇总交给主人私聊的 agent，让**它按人设**说给主人听。
    /// </summary>
    /// <returns>真的发出去了（≥1 条）为 <c>true</c>；否则 <c>false</c>（调用方回落直发）。</returns>
    /// <remarks>
    /// 三条硬约束写进指令里：不漏项、不编造、不把正文全文倒出来。
    /// 模型偶尔会判断"不用回"（返回 0 条）——那不是错误，只是这条路径没成，回落即可。
    /// </remarks>
    private async Task<bool> TryHandToAgentAsync(
        IReadOnlyList<StoredMail> pending,
        string digestText,
        ChatRef target,
        CancellationToken ct)
    {
        var instruction = $"""
            这是一次**邮件汇总**（{pending.Count} 封），请用你自己的语气转告主人。
            要求：
            1. 不要漏封；每封至少说清「谁发的、主题、要不要处理」。
            2. 摘要里没有的信息**不要编**。
            3. 不要把整段原文照抄过来，像人一样整理成一两条消息即可。
            4. 主人没问的事别展开；发完就停。

            下面是汇总数据（系统生成，供你参考）：
            {digestText}
            """;

        try
        {
            // 邮件汇总是**非关键**调用：额度到硬线时该被拦（11-05 事故就是从它循环烧起来的）
            using var purposeScope = CallPurposeScope.Begin(CallPurpose.MailDigest);
            var result = await _agents
                .GetOrCreate(target)
                .RunAsync(
                    new Agent.AgentRunRequest
                    {
                        Chat = target,
                        Sender = SyntheticSender,
                        UserText = instruction,
                        Segments = [new TextSegment(instruction)],
                        Now = BeijingTime.Now,
                    },
                    ct)
                .ConfigureAwait(false);

            if (result.MessagesSent > 0)
            {
                return true;
            }

            _logger.Information("邮件汇总：人格 agent 本轮没有发送（MessagesSent=0），走直发回落");
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "邮件汇总交给人格 agent 失败，走直发回落");
            return false;
        }
    }

    /// <summary>
    /// 汇总转发到哪个平台的主人（B4 要求 4）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>默认跟驱动走</b>：B6（NapCat 下线）之后 <c>qq.driver</c> 只有一个可用值 ——
    /// 官方平台，所以默认平台就是 <c>qqbot</c>。旧 <c>qq</c> 平台仍然**可达**
    /// （历史私聊会话还在库里），但要靠 <see cref="ForwardPlatformKey"/> 显式指定。
    /// </para>
    /// <para>
    /// 优先级：显式覆盖键 <see cref="ForwardPlatformKey"/> &gt; 驱动推导（<c>qqbot</c>）
    /// &gt; <c>qqbot</c>。覆盖键只在库里写过才生效，所以升级不会静默改掉任何人的既有行为。
    /// </para>
    /// </remarks>
    protected virtual async Task<string> ResolveForwardPlatformAsync(CancellationToken ct)
    {
        var configured = await _settings.GetAsync(ForwardPlatformKey, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var value = configured.Trim().ToLowerInvariant();

            // ⚠️ 显式覆盖键也要确认**它指向的平台还活着**（2026-12-12 独立审查 P1-2）：
            //    库里可能存着 B6 之前写下的 `qq`。退役平台**没有通道**，发过去会撞
            //    CompositeMessageChannel 的「没有平台 qq 的通道」—— 于是每轮都失败、
            //    邮件永远待转发，日志里只有一条 Warning，看起来像"邮件服务坏了"。
            //    这里**不静默改写用户的配置**（那是别人的数据），只本轮按现役平台处理并告警，
            //    让日志有一句能查的话；要彻底清掉得由用户在客户端重存一次。
            if (!IsLivePlatform(value))
            {
                var live = LiveQqPlatform();
                _logger.Warning(
                    "邮件汇总的转发平台配的是已退役的 {Retired}（该平台已无通道），本轮按 {Live} 处理；"
                    + "建议在客户端「第三方平台接入」里重存一次以清掉这个旧值",
                    value, live);
                return live;
            }

            return value;
        }

        // 驱动已定死 official（napcat 会在启动校验里直接失败），所以正常路径就是 qqbot。
        // 仍按驱动判一次而不是写死：这条 fallback 是给"取回归档代码后 qq.driver=napcat"
        // 那条路留的，那时默认平台该回到旧的 qq（归档文档 §四 第 4 条）。
        return _server is { } server && !server.UseOfficialQq
            ? ZipperAIQQ.Server.Access.AccessKeys.DefaultPlatform
            : ZipperAIQQ.Channel.QqBot.QqBotChannel.PlatformName;
    }

    /// <summary>现役的 QQ 平台标识（B6 之后是 <c>qqbot</c>；取回归档代码跑 napcat 时回到 <c>qq</c>）。</summary>
    private string LiveQqPlatform() =>
        _server is { } server && !server.UseOfficialQq
            ? ZipperAIQQ.Server.Access.AccessKeys.DefaultPlatform
            : ZipperAIQQ.Channel.QqBot.QqBotChannel.PlatformName;

    /// <summary>
    /// 这个平台现在还有没有通道。
    /// </summary>
    /// <remarks>
    /// 唯一要防的就是"旧配置指向退役的 QQ 平台"这一类，所以判据写成一条：
    /// 退役标识等于 <c>AccessKeys.DefaultPlatform</c>（<c>qq</c>），且在官方驱动下它已无通道。
    /// 不建成"查目录表"是因为本类拿的是 <c>ServerOptions</c> 快照而非容器 —— 一行判断最不容易漂。
    /// </remarks>
    private bool IsLivePlatform(string platform) =>
        !string.Equals(
            platform,
            ZipperAIQQ.Server.Access.AccessKeys.DefaultPlatform,
            StringComparison.OrdinalIgnoreCase)
        || _server is { UseOfficialQq: false };

    /// <summary>主动消息预检（B4）；没有守卫时一律放行（<c>qq</c> / <c>douyin</c> 与单测）。</summary>
    private async Task<ProactiveSendCheck> CheckProactiveAsync(ChatRef target, CancellationToken ct)
    {
        if (_proactive is null)
        {
            return ProactiveSendCheck.Ok;
        }

        return await _proactive
            .CheckAsync(target, SendSemantics.Proactive, ct)
            .ConfigureAwait(false);
    }

    /// <summary>直发回落：带重试，失败返回结果（<c>null</c> = 发送成功）。</summary>
    private async Task<MailDigestResult?> SendDirectAsync(
        string text,
        ChatRef target,
        int mailCount,
        CancellationToken ct)
    {
        var retries = Math.Max(0, _options.ForwardRetryCount);
        var failureCount = 0;

        while (true)
        {
            try
            {
                await _channel
                    .SendAsync(
                        new OutgoingMessage
                        {
                            Chat = target,
                            Segments = [new TextSegment(text)],
                        },
                        ct)
                    .ConfigureAwait(false);

                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var kind = SendFailureClassifier.Classify(ex);

                // 主动消息被拒（无权限 / 超配额）：Q-4 已定**不重试**，
                // 再等 1/2/4 秒也是同一个结果，只是把"为什么没发出去"拖晚几秒。
                if (ProactiveFailureText.IsUnretryable(ex))
                {
                    _logger.Error(
                        ex,
                        "邮件汇总被平台拒绝（主动消息），不重试，{Count} 封保持待转发",
                        mailCount);

                    return new MailDigestResult(
                        mailCount,
                        false,
                        $"{ProactiveFailureText.Explain(ex)}（邮件仍待转发）。");
                }

                // 通道不可用：再等 1/2/4 秒也发不出去。直接交回上层冷却，别再白等（F-2）。
                if (SendFailureClassifier.IsChannelDown(kind))
                {
                    _logger.Error(
                        ex,
                        "邮件汇总发送失败：通道不可用（{Kind}），放弃本轮重试，{Count} 封保持待转发",
                        kind, mailCount);

                    return new MailDigestResult(
                        mailCount,
                        false,
                        $"通道不可用（{kind}）：{ProactiveFailureText.Explain(ex)}（邮件仍待转发）。");
                }

                if (failureCount >= retries)
                {
                    // 不标记已转发：邮件留在待转队列里，下一轮继续试
                    _logger.Error(
                        ex,
                        "邮件汇总发送失败（{Kind}，已重试 {Retries} 次），{Count} 封保持待转发",
                        kind, failureCount, mailCount);

                    return new MailDigestResult(
                        mailCount,
                        false,
                        $"发送到主人私聊失败（{kind}）：{ProactiveFailureText.Explain(ex)}"
                        + $"（已重试 {failureCount} 次，邮件仍待转发）。");
                }

                failureCount++;
                var delay = RetryDelay(failureCount);

                _logger.Warning(
                    "邮件汇总发送失败，第 {Attempt} 次重试：等待 {DelayMs}ms 原因={Reason}",
                    failureCount, (int)delay.TotalMilliseconds, ex.Message);

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>组汇总文本：标题 + 每封的 时间/发件人/主题/摘要/是否需处理，**不含正文**。</summary>
    private static string BuildDigest(IReadOnlyList<StoredMail> mails)
    {
        var builder = new StringBuilder();
        builder.Append("📬 邮件汇总（").Append(mails.Count).AppendLine(" 封）");

        var index = 0;
        foreach (var mail in mails)
        {
            index++;

            builder.AppendLine();
            builder.Append(index).Append(". ");

            if (mail.Summary?.NeedsAction == true)
            {
                builder.Append("⚠️ 需要处理｜");
            }

            builder.Append('[').Append(BeijingTime.FormatShort(mail.SentAt)).Append("] ")
                .AppendLine(MailText.DescribeSender(mail.FromName, mail.FromAddress));
            builder.Append("   主题：").AppendLine(mail.Subject);
            builder.Append("   摘要：").AppendLine(SummaryText(mail.Summary));
        }

        builder.AppendLine();
        builder.Append("（正文不转发，详情请在客户端邮件列表查看）");

        return builder.ToString().TrimEnd();
    }

    /// <summary>摘要位的内容：成功用摘要，失败带原因 —— 失败也要转，别让人以为漏了信。</summary>
    private static string SummaryText(MailSummaryRow? row)
    {
        if (row is null)
        {
            return "（摘要未完成）";
        }

        if (!row.IsOk)
        {
            return string.IsNullOrWhiteSpace(row.Error)
                ? "（摘要失败：原因未知）"
                : $"（摘要失败：{row.Error}）";
        }

        return string.IsNullOrWhiteSpace(row.Text) ? "（摘要为空）" : row.Text;
    }
}
