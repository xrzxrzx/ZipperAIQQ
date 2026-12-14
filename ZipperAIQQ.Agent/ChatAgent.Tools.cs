using Microsoft.Extensions.AI;
using ZipperAIQQ.Agent.Search;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Tools;

namespace ZipperAIQQ.Agent;

public sealed partial class ChatAgent
{
    /// <summary>
    /// 组装本次调用可用的工具：基础工具 + **按角色**可用的文件工具。
    /// </summary>
    /// <remarks>
    /// 不可用的工具**连 schema 都不给模型** —— 比「看得见但调不动」更省 token，也少试探。
    /// 但可见性**不是**唯一防线：每个文件工具执行前还会再过一次门禁。
    /// 过滤口径三层：**平台归属 → 策略开关 → 角色**。平台放最前，是因为它由会话本身决定，
    /// 不该靠人工去策略页里关（一台机器同时接两个平台时那种关法必然关错）。
    /// </remarks>
    private List<AITool> BuildTools(AgentRunRequest request, AIFunction sendMessage)
    {
        var context = new ToolCallContext
        {
            Chat = request.Chat,
            Sender = request.Sender,
            Role = _roles.Resolve(request.Sender.UserId, request.Chat.Platform),
            // 入站段要给工具看：gallery_save 要"存这条消息里最近的那张图"
            Batch = request.Batch,
            Segments = request.Segments,
        };

        var tools = new List<AITool>
        {
            sendMessage,
        };

        tools.AddRange(GalleryTools.Create(
            context, _permissionGate, _gallery, _workspace, _imageFetcher, _logger));

        tools.AddRange(FileTools.Create(context, _permissionGate, _workspace, _fileMaxBytes));
        tools.AddRange(ScheduleTools.Create(context, _permissionGate, _schedules));

        // 查历史：模型只看得到热窗那十几条，没有这个工具时它会瞎编"我们之前聊过…"
        // 跨会话搜索按权限给：这是读**别人的对话**，只给管理员/主人
        var canCrossSession = _permissionGate.IsAllowed(ToolCapability.CrossSessionHistory, context.Role);
        tools.AddRange(MessageTools.Create(_store, request.Chat, maxResults: 30, allowCrossSession: canCrossSession));

        // R-09 评估结论：先补跨会话语义召回（不建图）
        tools.AddRange(MemoryRecallTool.Create(_retriever, context, _policy));

        // 主动给别人发消息（管理员）：让 AI 能跨会话传话，而不只是被动回当前会话
        tools.AddRange(SendToOtherSessionTool.Create(
            _channel, context, _permissionGate, _configs, maxResults: 10));

        // 平台信息查询 / 写资料（<c>query_napcat_api</c> / <c>poke_someone</c> / <c>set_my_signature</c>）
        // 已随 NapCat 归档下线（B6）：官方平台没有"任意 action 调用""戳一戳""改签名"这三样能力
        // （B0 实测 §3.5），留一个"调了必失败"的工具只会让模型把失败说成成功。
        // 跨平台通讯录（<c>query_contacts</c>）走独立的 <c>IPlatformContacts</c>，见下方。
        // 策略过滤（#28）：关掉的工具不给 schema；角色不够的也不给。
        // 可见性不是唯一防线 —— 每个工具执行前仍会再过一次门禁。
        if (_webSearch is { IsAvailable: true })
        {
            tools.AddRange(WebSearchTool.Create(_webSearch));
        }

        // 全家桶媒体（B2-b）：OCR / TTS。可用性与权限**双条件**，
        // 不可用就一个都不给 —— 与 web_search 同口径（宁可少让它试，也别让它反复撞墙）。
        if (_media is { } media && (media.OcrAvailable || media.TtsAvailable))
        {
            tools.AddRange(MediaTools.Create(
                context,
                _permissionGate,
                _workspace,
                _mediaUploadMaxBytes,
                media,
                _imageFetcher,
                request.Segments,
                _logger,
                _toolUsage));
        }

        // 邮件双通道（B3）：渲染画面 / 原文直读。未装配时两个工具都不出现；
        // 装配了也按能力码分流 —— 渲染缺（外置件没了）就只给原文那一个。
        if (_mailReader is { } mailReader)
        {
            tools.AddRange(MailTools.Create(
                context, _permissionGate, mailReader, _configs, _logger));
        }

        // 抖音视频理解（B4）：抽帧 / 人声转写。底座没连上时 CanRead=false，两个工具都不出现；
        // ASR 缺（没 key / 关了开关）时只给抽帧那一个。
        if (_videoReader is { } videoReader)
        {
            tools.AddRange(VideoTools.Create(videoReader, context, _permissionGate, _logger));
        }

        // 抖音评论区（B5）：读评论 + 回评论。底座没连上时 CanRead=false，工具不出现；
        // 写开关关着时 CanReply=false，回评论工具不出现（模型连"能不能回"都看不见）
        if (_commentReader is { } commentReader)
        {
            tools.AddRange(CommentTools.Create(
                commentReader, _commentReplier, context, _permissionGate, _configs, _logger));
        }

        // 平台专用工具（决策五 / S3-E）：抖音侧要单独的数据源（sidecar 的 query.contacts），
        // 所以按平台取目录；取不到（抖音未接入）这组工具**不出现**，而不是出现后报错。
        if (_platformContacts is not null)
        {
            tools.AddRange(DouyinTools.Create(_platformContacts, context, _policy));

            // I-2：跨平台通讯录（所有平台的人/群汇总，带平台标签）
            tools.AddRange(CrossPlatformTools.Create(_platformContacts, context, _policy));
        }

        var allowed = new List<AITool>(tools.Count);
        foreach (var tool in tools)
        {
            // 平台专用工具（抖音的好友 / 群 / 视频 / 评论区）只在自己的平台上给模型看。
            // 为什么必须在**可见性**这层拦：抖音会话下复合通道的 IContactDirectory 是转发
            // QQ 主平台的，工具会被原样塞进列表 —— 模型于是以为"这儿也能查抖音好友"，
            // 调用失败了它还会把失败当成功回给用户（幻觉成功）。连 schema 都不给，就没有这个念头。
            // 平台 + 能力**两道**判据（独立审查 P1-7 / A-8）：
            // 平台位回答"这类工具属不属于这个平台"；能力位回答"这条通道真的做不做得到"。
            // ⚠️ 必须用 CapabilitiesFor(platform) 而不是 Capabilities —— 后者是复合通道的
            //    **并集**：复合通道里若有一条支持某能力的通道，并集就会带上该能力，
            //    不支持该能力的会话里照样漏出对应工具，模型调了才发现用不了（A-8 等于没做）。
            if (!ToolCatalog.IsAvailableOn(
                    tool.Name,
                    request.Chat.Platform,
                    _channel.CapabilitiesFor(request.Chat.Platform)))
            {
                continue;
            }

            var capability = ToolCatalog.CapabilityOf(tool.Name);
            var fallback = capability is null ? Role.Normal : PermissionGate.DefaultRoleOf(capability.Value);

            if (!_policy.IsEnabled(PolicyCategory.Tool, tool.Name))
            {
                continue;
            }

            if (context.Role < _policy.MinRole(PolicyCategory.Tool, tool.Name, fallback))
            {
                continue;
            }

            allowed.Add(tool);
        }

        return allowed;
    }
}
