using System.Text;
using Microsoft.Extensions.AI;
using ZipperAIQQ.Agent.Cost;
using ZipperAIQQ.Agent.Express;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Storage.Personas;

namespace ZipperAIQQ.Agent;

public sealed partial class ChatAgent
{
    /// <summary>
    /// 「你和当前说话的人是什么关系」—— 主人是谁、现在这个人是不是主人。
    /// </summary>
    /// <remarks>
    /// 只给号码不够：模型知道「主人是 10001」，但不会把它和好友列表里的
    /// 「拉链」对应起来，于是对话里完全不认人（实测）。
    /// 所以这里同时给**昵称**和**当前身份判断**。
    /// </remarks>
    private async Task<string> BuildRelationshipNoteAsync(
        string senderId,
        string platform,
        CancellationToken ct)
    {
        string? ownerId = null;
        string? ownerName = null;

        // 优先走注入的 IOwnerLookup（Server 用 AccessSettings 实现：每平台一套 owner + 旧键回退）。
        // 老逻辑直接读死键 owner.userId —— 那只代表 QQ，抖音会话里主人永远认不出来（2026-10-28 实测）。
        if (_ownerLookup is not null)
        {
            try
            {
                (ownerId, ownerName) = await _ownerLookup.GetAsync(platform, ct).ConfigureAwait(false);
            }
            catch
            {
                // 查不到就当没设主人，不影响这一轮对话
            }
        }
        else
        {
            try
            {
                ownerId = await _settings.GetAsync("owner.userId", ct).ConfigureAwait(false);
                ownerName = await _settings.GetAsync("owner.name", ct).ConfigureAwait(false);
            }
            catch
            {
                // 读不到就当没设主人
            }
        }

        var hasOwner = !string.IsNullOrWhiteSpace(ownerId);

        // 「是不是主人」以**角色解析**为准（每平台一套）；id 相等只是兜底，
        // 万一角色还没加载出来也能认出本人。
        var isOwner = hasOwner &&
            (string.Equals(senderId, ownerId, StringComparison.Ordinal) ||
             _roles.Resolve(senderId, platform) == Role.Owner);

        var ownerLabel = string.IsNullOrWhiteSpace(ownerName) ? "（未命名）" : ownerName;

        var sb = new StringBuilder();
        sb.AppendLine("【你和当前说话的人的关系】");
        sb.Append(PromptRules.Relationship(hasOwner, isOwner, ownerLabel, ownerId));

        // 明确"当前这个人的身份"：只写"主人是 X"不够 —— 换个会话模型就分不清眼前这位是谁，
        // 于是把主人当陌生人（2026-10-28 用户实测：其他会话里"不认识我"）。
        var role = _roles.Resolve(senderId, platform);
        var roleLabel = role switch
        {
            Role.Owner => "主人（你自己人，要认得、要有称呼）",
            Role.Admin => "管理员（可以指挥你的常客，但不是主人）",
            _ => "普通成员 / 陌生人（按人设正常应对，别当成熟人）",
        };

        sb.AppendLine().Append($"【当前说话的人】{senderId} —— 在这套配置里是：{roleLabel}");

        // R-08：主人的跨平台账号一次给全 —— 否则模型被问「我那个群」时只会看当前平台。
        if (_ownerLookup is not null)
        {
            try
            {
                var accounts = await _ownerLookup.GetAllAsync(ct).ConfigureAwait(false);
                if (accounts.Count > 1)
                {
                    sb.AppendLine().Append("【主人账号（跨平台）】")
                      .Append(string.Join("；", accounts.Select(a =>
                          $"{a.Platform}: {a.OwnerName ?? a.OwnerId}（{a.OwnerId}）")))
                      .Append("。跨平台找人 / 查群时按平台标识区分。");
                }
            }
            catch
            {
                // 查不到就当没有：不能因为跨平台联想失败影响本轮回复
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>算本轮预算；关掉（Enabled=false）返回 null = 回退到只看软提示。</summary>
    private async Task<ReplyLengthBudget?> ResolveLengthBudgetAsync(
        AgentRunRequest request, string? selfId, CancellationToken ct)
    {
        if (_replyLength is not { Enabled: true })
        {
            return null;
        }

        // 可回退（J-3）：运行时开关 `reply.length.enabled=false` → 退回「只有软提示」的旧行为
        try
        {
            var flag = await _settings.GetAsync("reply.length.enabled", ct).ConfigureAwait(false);
            if (string.Equals(flag?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
        catch
        {
            // 读不到开关按启用处理
        }

        ReplyMode mode;
        try
        {
            mode = _replyModes is null
                ? ReplyMode.Every
                : await _replyModes.GetModeAsync(request.Chat.SessionId, ct).ConfigureAwait(false);
        }
        catch
        {
            mode = ReplyMode.Every;   // 读不到模式按最宽松处理，别因为判长度失败改变回复行为
        }

        var mentioned = request.Chat.Type == Channel.Models.ChatType.Private ||
                        (!string.IsNullOrWhiteSpace(selfId) && request.Segments
                            .OfType<Channel.Models.MentionSegment>()
                            .Any(m => string.Equals(m.UserId, selfId, StringComparison.Ordinal)));

        var scene = ReplyLengthPolicy.Decide(mode, request.Chat.Type, mentioned, request.UserText);
        return ReplyLengthPolicy.BudgetFor(scene, _replyLength);
    }

    /// <summary>
    /// 本轮档位留痕（A-19：日志里能核到本轮注入的是哪一档）。
    /// </summary>
    /// <remarks>
    /// 日常档且没有会话覆盖时**不打**：那是默认值，每轮一条等于刷屏；
    /// 非日常档量很小，而「改了档之后到底注入的是哪一档」正是要核的那几轮。
    /// </remarks>
    private void LogExpressLevel(
        ExpressSettings? settings, ExpressLevel level, bool isGroup, string sessionId)
    {
        if (settings is null)
        {
            return;
        }

        var overridden = settings.SessionOverrides.ContainsKey(sessionId);
        if (level == ExpressLevel.Daily && !overridden)
        {
            return;
        }

        _logger.Information(
            "表达档位：本轮注入 {Level}（来源 {Source}，{Scope}，会话 {SessionId}）",
            ExpressLevelText.ToLabel(level),
            overridden ? "会话覆盖" : isGroup ? "群上限/全局" : "全局",
            isGroup ? "群聊" : "私聊",
            sessionId);
    }

    /// <summary>免拒绝校准的重生成（B6）：让模型把同一件事换个说法说一遍。</summary>
    /// <remarks>
    /// <para>
    /// 只带「指令 + 规则段 + 这段话」三条，**不带整段上下文**：
    /// 上下文里的自我审查句式会把它重新带回来，而且那样一次重生成就是一次完整对话的钱。
    /// </para>
    /// <para>
    /// 但**必须带规则段**（档位）：只给「换个说法」会让重写句与人设 / 档位脱钩 ——
    /// 露骨档的一次校准反而把话写回平淡，那就成了「越校准越不放开」。
    /// </para>
    /// </remarks>
    private async Task<string?> RegenerateForExpressAsync(
        string text,
        ExpressSettings settings,
        ExpressLevel level,
        bool isOwner,
        bool isGroup,
        CancellationToken ct)
    {
        try
        {
            using var purpose = CallPurposeScope.Begin(CallPurpose.ExpressRewrite);

            var rules = PromptRules.ExpressLiberty(level, isOwner, isGroup, settings.CustomRules);

            var response = await _clients.Current.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, ExpressHygiene.RegenerateInstruction + "\n\n" + rules),
                    new ChatMessage(ChatRole.User, text),
                ],
                cancellationToken: ct).ConfigureAwait(false);

            var rewritten = response.Text?.Trim();
            return string.IsNullOrWhiteSpace(rewritten) ? null : rewritten;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "免拒绝校准重生成失败（会话 {SessionId}），照发原文", SessionId);
            return null;
        }
    }

    /// <summary>让模型把超长回复压缩到预算内（J-2；拍板选择「重写」而不是粗暴截断）。</summary>
    private async Task<string> CondenseAsync(string text, int maxChars, CancellationToken ct)
    {
        try
        {
            using var purpose = CallPurposeScope.Begin(CallPurpose.Compression);
            var response = await _clients.Current.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System,
                        "把用户给你的这段话压缩改写：保留要点与语气，不要新增内容，不要解释你在做什么。只输出改写后的正文。"),
                    new ChatMessage(ChatRole.User, "控制在 " + maxChars + " 字以内：" + Environment.NewLine + text),
                ],
                cancellationToken: ct).ConfigureAwait(false);

            var rewritten = response.Text?.Trim();
            return string.IsNullOrWhiteSpace(rewritten) ? text : rewritten;
        }
        catch
        {
            // 改写失败就退回原文，交给本地句末裁剪兜底
            return text;
        }
    }

    private static string BuildPersonaText(Persona persona)
    {
        var name = persona.Name?.Trim();

        // "persona" 是全局文件的默认名，不是真名，别写进 system
        var isDefaultName = string.IsNullOrWhiteSpace(name) ||
                            name.Equals("persona", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder();

        // ⚠️ 关键：人设是**行为指令**，不是背景资料。
        // 只贴一段「蓝发猫耳少女、说话简短」时，模型会把它当设定集存档，
        // 回复照样是标准问答腔（实测：问名字能答「小衣」，但语气完全没变）。
        sb.AppendLine("下面是你这个角色的设定。**它不是背景资料，是你说话的方式本身** ——");
        sb.AppendLine("语气、称呼、句子长短、用不用颜文字、有没有口头禅，都必须照着来。");
        sb.AppendLine("只描述外貌的条目（发色、衣服、身高）你自己心里知道就行，不必刻意说出来，"
                    + "但它暗示的气质要体现在语气里。");
        sb.AppendLine();

        if (!isDefaultName)
        {
            sb.AppendLine($"你的名字是「{name}」。别人问你是谁，就回答这个，不要编别的名字。");
            sb.AppendLine();
        }

        sb.Append(persona.Content);

        return sb.ToString();
    }

    /// <summary>
    /// 按角色生成「能力限制」说明，塞进重注入 system。
    /// </summary>
    /// <remarks>
    /// 工具不可见时**必须显式告知**，否则模型会编造"已完成" ——
    /// 这是实测抓到的：普通成员要求写文件，它回「test2.txt 建好了」，工作区空空如也。
    /// </remarks>
    /// <summary>平台的中文名（只用于给模型看的文字，未登记的平台原样返回）。</summary>
    /// <remarks>
    /// 文案只有一处（<see cref="ToolPlatforms.DisplayName"/>）：<c>qq</c> 与 <c>qqbot</c> 对用户都是「QQ」，
    /// 官方平台带括号注记，用来区分两套身份（QQ 号 vs 32 位 openid）。
    /// 这是**提示词**里的字，改它会牵动模型措辞 —— 正因如此才和客户端 UI 共用同一份，
    /// 免得"改了一边忘了另一边"；将来真要分叉就在本方法里分，不要另写一张表。
    /// </remarks>
    private static string PlatformLabel(string platform) => ToolPlatforms.DisplayName(platform);

    private string BuildCapabilityNote(Role role)
    {
        var missing = new List<string>();

        if (!_permissionGate.IsAllowed(ToolCapability.ReadFile, role))
        {
            missing.Add("读文件");
        }

        if (!_permissionGate.IsAllowed(ToolCapability.WriteFile, role))
        {
            missing.Add("写文件");
        }

        if (!_permissionGate.IsAllowed(ToolCapability.DeleteFile, role))
        {
            missing.Add("删除文件");
        }

        return missing.Count == 0
            ? string.Empty
            : $"【能力限制】你当前**没有**{string.Join("、", missing)}的能力（不是权限被拒，是这些工具根本没提供给你）。" +
              "被要求做这些事时，**明确说做不到**，不要声称已经完成。";
    }

    /// <summary>
    /// 把检索到的早期对话渲染成一段前置说明。
    /// </summary>
    /// <remarks>
    /// 明确标成「可能相关」而不是直接混进对话：模型需要知道这些是**参考材料**，
    /// 不一定都要回应，否则会把几天前的话当成本轮刚说的内容接上来。
    /// </remarks>
    private static string BuildMemoryBlock(IReadOnlyList<Storage.Messages.StoredMessage> related)
    {
        if (related.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("【可能相关的早期对话】（供参考，不一定要回应）");
        foreach (var item in related)
        {
            sb.Append('[').Append(BeijingTime.Format(item.Message.OccurredAt)).Append("] ")
              .Append(item.Message.Sender.DisplayName).Append('：')
              .AppendLine(item.Message.PlainText);
        }
        sb.AppendLine();
        sb.Append("【当前消息】");
        return sb.ToString();
    }

    /// <summary>
    /// 构建发给模型的当前消息。**有图片时走多模态**（deepseek-flash 支持视觉输入）。
    /// </summary>
    /// <remarks>
    /// 只对**当前消息**这样做：历史里的图片仍是 <c>[图片]</c> 占位。
    /// 否则每轮都要把所有历史图片重传一遍，token 会迅速烧光，
    /// 而且旧图对当前这轮几乎没有价值。
    /// </remarks>
    private async Task<ChatMessage> BuildUserMessageAsync(
        AgentRunRequest request, string textVersion, CancellationToken ct)
    {
        var hasImage = request.Segments.Any(s => s is ImageSegment { Url: not null });
        if (!hasImage)
        {
            return new ChatMessage(ChatRole.User, textVersion);
        }

        var contents = new List<AIContent>
        {
            new TextContent($"[{BeijingTime.Format(request.Now)}] {request.Sender.DisplayName}："),
        };

        foreach (var segment in request.Segments)
        {
            switch (segment)
            {
                case TextSegment text:
                    contents.Add(new TextContent(text.Text));
                    break;

                case FaceSegment:
                    // 表情表已废弃：查不到名字了，但必须告诉模型"这里是个表情"（见 RenderSegments）
                    contents.Add(new TextContent("[表情]"));
                    break;

                case RecordSegment record:
                    contents.Add(new TextContent(RecordDisplay.Render(record)));
                    break;

                case ImageSegment image when Uri.TryCreate(image.Url, UriKind.Absolute, out _):
                    contents.Add(await Media.ImageContentBuilder
                        .BuildAsync(image, _imageFetcher, _imageConverter, ct)
                        .ConfigureAwait(false));
                    break;

                case ImageSegment:
                    contents.Add(new TextContent("[图片]"));
                    break;

                case MentionSegment mention:
                    contents.Add(new TextContent("@" + mention.UserId + " "));
                    break;
            }
        }

        return new ChatMessage(ChatRole.User, contents);
    }

    /// <summary>
    /// 把消息片段渲染成 AI 能读的文本（表情会变成 [微笑] 这类名字）。
    /// </summary>
    /// <remarks>
    /// 不能直接用 PlainText —— 它只含文本段，表情会被静默丢掉，
    /// 表现出来就是「AI 读不了表情」。
    /// </remarks>
    private string RenderContent(AgentRunRequest request)
    {
        // 积压合并：把这一批里每条都渲染成一行，让模型看到完整上下文
        if (request.Batch.Count > 1)
        {
            var lines = request.Batch.Select(m =>
                "[" + BeijingTime.Format(m.OccurredAt) + "] " + m.Sender.DisplayName + "：" +
                RenderSegments(m.Segments, m.PlainText));
            return string.Join("\n", lines);
        }

        return RenderSegments(request.Segments, request.UserText);
    }

    private string RenderSegments(IReadOnlyList<MessageSegment> segments, string fallback)
    {
        if (segments.Count == 0)
        {
            return fallback;
        }

        var sb = new StringBuilder();
        foreach (var segment in segments)
        {
            sb.Append(segment switch
            {
                TextSegment text => text.Text,
                // 入站表情：表情表已废弃（2026-12-13 改图库），查不到名字了，
                // 但**必须让模型知道"对方发了个表情"** —— 什么都不给，它会把表情当成消息里的空白。
                FaceSegment => "[表情]",
                // 语音：**转写已在通道层完成**（FR-1.5），这里只负责呈现结果
                RecordSegment record => RecordDisplay.Render(record),
                // 历史里的图片：**当前消息**会把图作为 UriContent 传给模型（多模态），
                // 但历史回放只能给占位文本 —— 所以这里标"历史"，不要让它以为现在也看不见。
                ImageSegment => "[图片]",
                // 表情包：带上 emoji id，模型**原样复制**这个标记就能发回同一张
                MfaceSegment mface => string.IsNullOrEmpty(mface.EmojiId)
                    ? "[表情包:" + (mface.Summary ?? "动画表情") + "]"
                    : "[表情包:" + (mface.Summary ?? "动画表情") + "|emoji=" + mface.EmojiId + "]",
                MentionSegment mention => "@" + mention.UserId + " ",
                ReplySegment => string.Empty,
                _ => string.Empty,
            });
        }

        var rendered = sb.ToString().Trim();
        return rendered.Length > 0 ? rendered : fallback;
    }

    // 语音段的渲染见 RecordDisplay（三种情形要分开，那段判断自带单测）
}
