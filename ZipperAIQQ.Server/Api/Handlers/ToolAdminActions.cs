using System.Text.Json;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Api.Handlers;

/// <summary>列出工具 / 命令两类能力的开关与权限（问题记录 #28）。</summary>
/// <remarks>
/// 第三类（平台 API / OneBot action 白名单）随 NapCat 归档下线（B6）。
/// <see cref="PolicyCategory.ChannelApi"/> 仍可解析，只为读得懂库里既有的策略行。
/// </remarks>
public sealed class GetToolCatalogAction : IApiAction
{
    private readonly IExecutionPolicy _policy;

    public GetToolCatalogAction(IExecutionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policy = policy;
    }

    public string Name => "getToolCatalog";

    public Task<object?> HandleAsync(JsonElement payload, CancellationToken ct) =>
        Task.FromResult<object?>(_policy.Catalog
            .Select(item => new
            {
                category = ExecutionPolicy.CategoryKey(item.Category),
                categoryLabel = CategoryLabel(item.Category),
                key = item.Key,
                label = item.Label,
                enabled = _policy.IsEnabled(item.Category, item.Key, item.DefaultEnabled),
                role = _policy.MinRole(item.Category, item.Key, item.DefaultRole).ToString(),
                defaultRole = item.DefaultRole.ToString(),
                hardFloor = item.HardFloor?.ToString(),

                // 平台归属（S3-D / 决策五）：客户端按平台分组展示。
                // 命令与平台 API 两类不是"工具"，一律给全部平台（前端会归到「通用」组）。
                platforms = ToPlatformIds(item.Platforms),
            })
            .ToList());

    /// <summary>把平台标志位拆成平台标识数组（供客户端分组）。</summary>
    /// <remarks>
    /// 转换本身在 <see cref="ToolPlatforms.IdsOf"/>：那里遍历 <c>ToolPlatforms.Known</c> 全表，
    /// 加平台时不会漏翻这一段（这段原本是手写 <c>if</c>，加 <c>qqbot</c> 时就漏了）。
    /// 标识与 <c>ChatRef.Platform</c> 同口径，不写字面量。
    /// </remarks>
    private static List<string> ToPlatformIds(ToolPlatform platforms) =>
        ToolPlatforms.IdsOf(platforms).ToList();

    private static string CategoryLabel(PolicyCategory category) => category switch
    {
        PolicyCategory.Tool => "工具",
        PolicyCategory.Command => "命令",
        // 已无产出方（NapCat 下线）；留着文案是为了历史策略行在页面上还能显示成人话
        _ => "平台 API（已归档）",
    };
}

/// <summary>
/// 写入策略（开关 + 最低角色），**即时生效**。
/// </summary>
/// <remarks>
/// payload：<c>{ "items": [ { "category":"tool", "key":"file_delete", "enabled":true, "role":"Admin" } ] }</c>
/// 低于硬底线的写入直接拒绝 —— 可配置不等于可以配成危险。
/// </remarks>
public sealed class SetToolPolicyAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly IRuntimeSettingsStore _settings;
    private readonly IExecutionPolicy _policy;
    private readonly IConfigStore _configs;

    public SetToolPolicyAction(
        IRuntimeSettingsStore settings,
        IExecutionPolicy policy,
        IConfigStore configs)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(configs);

        _settings = settings;
        _policy = policy;
        _configs = configs;
    }

    public string Name => "setToolPolicy";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            throw new ApiException(ApiResponse.BadRequest, "payload 需要 { items: [ { category, key, enabled?, role? } ] }。");
        }

        var pending = new List<(PolicyItem Item, bool? Enabled, Role? Role)>();

        foreach (var element in items.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("category", out var categoryElement) ||
                categoryElement.ValueKind != JsonValueKind.String ||
                !element.TryGetProperty("key", out var keyElement) ||
                keyElement.ValueKind != JsonValueKind.String)
            {
                throw new ApiException(ApiResponse.BadRequest, "每一项都需要 category 与 key（字符串）。");
            }

            var category = ParseCategory(categoryElement.GetString());
            var key = keyElement.GetString()?.Trim();
            var item = _policy.Catalog.FirstOrDefault(i =>
                i.Category == category && string.Equals(i.Key, key, StringComparison.Ordinal));

            if (item is null)
            {
                throw new ApiException(ApiResponse.BadRequest, $"目录里没有这一项：{category}/{key}");
            }

            bool? enabled = null;
            if (element.TryGetProperty("enabled", out var enabledElement))
            {
                if (enabledElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new ApiException(ApiResponse.BadRequest, $"{key}.enabled 必须是 true / false。");
                }

                enabled = enabledElement.GetBoolean();
            }

            Role? role = null;
            if (element.TryGetProperty("role", out var roleElement))
            {
                if (roleElement.ValueKind != JsonValueKind.String ||
                    !Enum.TryParse<Role>(roleElement.GetString(), ignoreCase: true, out var parsed))
                {
                    throw new ApiException(ApiResponse.BadRequest,
                        $"{key}.role 只能是 Normal / Whitelist / Admin / Owner。");
                }

                if (item.HardFloor is { } floor && parsed < floor)
                {
                    throw new ApiException(ApiResponse.BadRequest,
                        $"{key} 的硬底线是 {floor}，不允许放宽到 {parsed}。");
                }

                role = parsed;
            }

            if (enabled is null && role is null)
            {
                throw new ApiException(ApiResponse.BadRequest, $"{key} 至少要给 enabled 或 role。");
            }

            pending.Add((item, enabled, role));
        }

        var applied = new List<PolicyItem>();

        foreach (var (item, enabled, role) in pending)
        {
            var changed = false;

            if (enabled is not null &&
                _policy.IsEnabled(item.Category, item.Key, item.DefaultEnabled) != enabled.Value)
            {
                await _settings.SetAsync(
                    ExecutionPolicy.BuildKey(item.Category, item.Key, "enabled"),
                    enabled.Value ? "1" : "0",
                    ct).ConfigureAwait(false);
                changed = true;
            }

            if (role is not null &&
                _policy.MinRole(item.Category, item.Key, item.DefaultRole) != role.Value)
            {
                await _settings.SetAsync(
                    ExecutionPolicy.BuildKey(item.Category, item.Key, "role"),
                    role.Value.ToString(),
                    ct).ConfigureAwait(false);
                changed = true;
            }

            if (changed)
            {
                applied.Add(item);
            }
        }

        if (applied.Count == 0)
        {
            // #10：同值重复保存不产生审计噪声
            return new { updated = 0, skipped = true };
        }

        await _policy.ReloadAsync(ct).ConfigureAwait(false);

        await _configs
            .AppendAuditAsync("setToolPolicy", Actor, string.Join(",", applied.Select(p => p.Key)), ct)
            .ConfigureAwait(false);

        return new { updated = applied.Count, skipped = false };
    }

    private static PolicyCategory ParseCategory(string? raw) => raw?.ToLowerInvariant() switch
    {
        "tool" => PolicyCategory.Tool,
        "command" => PolicyCategory.Command,
        "channelapi" or "channel_api" or "napcat" => PolicyCategory.ChannelApi,
        _ => throw new ApiException(ApiResponse.BadRequest,
            $"category 只能是 tool / command / channelapi（收到 {raw}）。"),
    };
}
