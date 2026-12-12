using System.Text.Json;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Server.Identity;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Api.Handlers;

/// <summary>
/// QQ 官方平台状态（迁移方案 B3）：连接 / AppID / 待认领主人 / 一次性口令 / 当前主人 / 放行清单。
/// </summary>
/// <remarks>
/// <para>
/// 为什么要一个**专用**状态接口，而不是把这几项塞进 <c>getStatus</c>：
/// <c>getStatus</c> 是跨平台的运维总览（运行时长 / 会话数 / 通道健康），
/// 而这里的东西是"首次上线要人工做一次"的**认领流程状态**，还会带出一个一次性口令 ——
/// 混进去等于每次查状态都在广播口令。
/// </para>
/// <para>
/// 字段的可见性是有讲究的（Q-3）：
/// </para>
/// <list type="bullet">
///   <item><b>待认领 openid 明文</b> —— 客户端要拿它去调 <c>bindQqBotOwner</c>，打码就绑不了；</item>
///   <item><b>当前主人打码</b> —— 只用来确认"是不是我"，不需要明文；</item>
///   <item><b>claimCode 明文</b> —— 它本来就是"在客户端看、在客户端抄"的东西；</item>
///   <item><b>appId 打码</b> —— 半截足够辨认是哪套机器人，避免把凭据的一部分当谈资散出去。</item>
/// </list>
/// </remarks>
public sealed class GetQqBotStatusAction : IApiAction
{
    private readonly IRuntimeSettingsStore _settings;
    private readonly QqBotOwnerBinding _binding;
    private readonly ServerOptions _options;
    private readonly IChatFilter _filter;
    private readonly IReadOnlyList<IRecoverableChannel> _channels;

    public GetQqBotStatusAction(
        IRuntimeSettingsStore settings,
        QqBotOwnerBinding binding,
        ServerOptions options,
        IChatFilter filter,
        IEnumerable<IRecoverableChannel> channels)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(channels);

        _settings = settings;
        _binding = binding;
        _options = options;
        _filter = filter;
        _channels = channels.ToList();
    }

    public string Name => "getQqBotStatus";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        const string platform = QqBotOwnerBinding.Platform;

        // 口令在这里补生成：认领记录由路由层写，客户端来问的时候才第一次被"看见"
        var claim = await _binding.EnsureClaimCodeAsync(ct).ConfigureAwait(false);
        var owner = await AccessSettings.GetOwnerAsync(_settings, platform, ct).ConfigureAwait(false);
        var scopeGroups = await AccessSettings
            .GetScopeGroupsAsync(_settings, platform, ct)
            .ConfigureAwait(false);

        // 官方通道只在 qq.driver=official 时注册 —— 没注册就是"没接入"，不是"断线"
        var channel = _channels.FirstOrDefault(
            c => string.Equals(c.Platform, platform, StringComparison.OrdinalIgnoreCase));

        return new
        {
            platform,
            driver = _options.QqDriver,
            official = _options.UseOfficialQq,

            // 三态：没接入（未注册）/ 已接入但断线 / 已连接。客户端据此决定提示哪一句
            available = channel is not null,
            connected = channel?.IsConnected ?? false,
            configured = _options.QqBot.IsConfigured,
            appId = QqBotOwnerBinding.Mask(_options.QqBot.AppId),

            owner = new
            {
                openId = QqBotOwnerBinding.Mask(owner),
                bound = !string.IsNullOrWhiteSpace(owner),
            },

            // 待认领：没有记录时**整体为 null**，客户端据此不渲染认领卡
            pendingClaim = claim.HasPendingClaim
                ? new
                {
                    openId = claim.OpenId,
                    nickname = claim.Nickname,
                    seenAt = claim.SeenAt,
                }
                : null,

            claimCode = claim.HasPendingClaim ? claim.ClaimCode : null,

            scopeGroups = scopeGroups.ToList(),
            scopeSessions = scopeGroups.Select(g => $"{platform}:g{g}").ToList(),
            alwaysAllow = _filter.AlwaysAllow(platform),
        };
    }
}

/// <summary>
/// 认领主人（B3 / Q-3）：<c>openid</c> + 一次性口令，校验通过才写 <c>access.qqbot.owner</c>。
/// </summary>
/// <remarks>
/// <para>
/// 状态机本身在 <see cref="QqBotOwnerBinding"/> 里（含并发串行化与"不覆盖已有主人"），
/// 这个 action 只做两件事：**取参数** 与 **把结局翻译成 HTTP 语义**。
/// </para>
/// <para>
/// 错误码的划分：<c>409 Conflict</c> 专给"已有主人"（这是"状态冲突、需要人先做别的动作"，
/// 不是参数写错）；其余失败都是 <c>400</c>（参数不对 / 口令不对 / 没有待认领记录）。
/// </para>
/// </remarks>
public sealed class BindQqBotOwnerAction : IApiAction
{
    private readonly QqBotOwnerBinding _binding;

    public BindQqBotOwnerAction(QqBotOwnerBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        _binding = binding;
    }

    public string Name => "bindQqBotOwner";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var openId = PayloadReader.GetString(payload, "openid")?.Trim();
        var code = PayloadReader.GetString(payload, "code")?.Trim();

        if (string.IsNullOrEmpty(openId) || string.IsNullOrEmpty(code))
        {
            throw new ApiException(
                ApiResponse.BadRequest,
                "payload 需要 openid 与 code（两者都从 getQqBotStatus 的 pendingClaim / claimCode 取）。");
        }

        var result = await _binding.BindAsync(openId, code, ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            var status = result.Outcome == QqBotBindOutcome.AlreadyBound
                ? ApiResponse.Conflict
                : ApiResponse.BadRequest;

            throw new ApiException(status, result.Reason, new
            {
                platform = QqBotOwnerBinding.Platform,
                reason = result.Outcome.ToString(),
            });
        }

        return new
        {
            platform = QqBotOwnerBinding.Platform,
            ownerId = QqBotOwnerBinding.Mask(openId),
            bound = true,
            effective = "immediate",
        };
    }
}

/// <summary>
/// 写主人放行清单（B3）：<c>access.qqbot.scopeGroups</c> = 允许放行的群 openid 数组。
/// </summary>
/// <remarks>
/// <para>
/// 为什么是"手工清单"而不是"扫出来的"：官方平台没有群列表 / 群成员列表（B0 §3.5 实测），
/// 主人到底在哪些群，服务端**无从得知** —— 只能由客户端逐群点选（U-8 若意外可用再谈回退）。
/// </para>
/// <para>
/// <c>groupOpenIds: []</c> 是**合法输入**（清空 = 只放行主人私聊），不是"坏 payload"：
/// 空清单与"从未配置"在这里同义，都退回"失败/未配置只降级到私聊"的老精神。
/// 缺这个字段才是 400 —— 分不清"我要清空"和"我忘了传"。
/// </para>
/// </remarks>
public sealed class SetQqBotScopeAction : IApiAction
{
    private readonly IRuntimeSettingsStore _settings;
    private readonly IOwnerScope _ownerScope;
    private readonly IConfigStore _configs;

    public SetQqBotScopeAction(
        IRuntimeSettingsStore settings,
        IOwnerScope ownerScope,
        IConfigStore configs)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(ownerScope);
        ArgumentNullException.ThrowIfNull(configs);

        _settings = settings;
        _ownerScope = ownerScope;
        _configs = configs;
    }

    public string Name => "setQqBotScope";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        const string platform = QqBotOwnerBinding.Platform;

        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("groupOpenIds", out var element))
        {
            throw new ApiException(
                ApiResponse.BadRequest,
                "payload 需要 groupOpenIds（group_openid 字符串数组；空数组 = 清空清单）。");
        }

        var groupOpenIds = ReadStringArray(element, "groupOpenIds")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        await _settings
            .SetAsync(AccessKeys.ScopeGroups(platform), string.Join(',', groupOpenIds), ct)
            .ConfigureAwait(false);

        // 立即生效：放行清单进了 AlwaysAllow，主人放行范围要跟着重算（不等 10 分钟轮询）
        _ = _ownerScope.RefreshAsync();

        await _configs
            .AppendAuditAsync("setQqBotScope", "http-client", $"{platform}:groups={groupOpenIds.Count}", ct)
            .ConfigureAwait(false);

        return new
        {
            platform,
            scopeGroups = groupOpenIds,
            scopeSessions = groupOpenIds.Select(g => $"{platform}:g{g}").ToList(),
            count = groupOpenIds.Count,
        };
    }

    private static List<string> ReadStringArray(JsonElement element, string field)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new ApiException(ApiResponse.BadRequest, $"{field} 必须是字符串数组。");
        }

        return element
            .EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()?.Trim() : null)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToList();
    }
}
