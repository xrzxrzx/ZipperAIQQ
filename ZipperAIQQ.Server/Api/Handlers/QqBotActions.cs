using System.Text.Json;
using Serilog;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Channel.Throttling;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Config;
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
///   <item><b>secret 只有 <c>hasSecret</c> / <c>secretSource</c></b> —— 明文、密文都不出现
///   （2026-12-13 加：凭据现在可以由客户端配，回显口径必须与 LLM key / 抖音 token 一致）。</item>
/// </list>
/// <para>
/// <b>配额余量（方案 §6.1 的第 6 类字段）</b>：B5 落地后每目标的桶与每日额度都在
/// <see cref="SendRateLimiter"/> 里，但它是藏在装饰链底下的私有实现。这里通过窄接口
/// <see cref="ISendQuotaReader"/> 只读地取一份快照出来，**目标明细只回主人私聊那一条** ——
/// 会话数量没有上限，把全仓额度都吐出来既没必要，也让这个接口成了"批量侦察"的入口。
/// </para>
/// </remarks>
public sealed class GetQqBotStatusAction : IApiAction
{
    private readonly IRuntimeSettingsStore _settings;
    private readonly QqBotOwnerBinding _binding;
    private readonly ServerOptions _options;
    private readonly IChatFilter _filter;
    private readonly IReadOnlyList<IRecoverableChannel> _channels;
    private readonly ISendQuotaReader _quota;

    public GetQqBotStatusAction(
        IRuntimeSettingsStore settings,
        QqBotOwnerBinding binding,
        ServerOptions options,
        IChatFilter filter,
        IEnumerable<IRecoverableChannel> channels,
        ISendQuotaReader? quota = null)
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
        _quota = quota ?? NullSendQuotaReader.Instance;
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

        // 凭据来源（B8，2026-12-13）：AppID 在两个地方都可能 —— 客户端配的（库）优先，
        // 其次是引导配置（环境变量 / YAML）。**只读不写**，且不看明文 secret：
        // 这里只需要"配没配 / 从哪来"，为这一句话去解一次密文是把明文往内存里多搬一趟。
        var storedAppId = await _settings
            .GetAsync(QqBotCredentials.AppIdKey, ct)
            .ConfigureAwait(false);
        var storedSecretCipher = await _settings
            .GetAsync(QqBotCredentials.AppSecretCipherKey, ct)
            .ConfigureAwait(false);

        var effectiveAppId = string.IsNullOrWhiteSpace(storedAppId)
            ? _options.QqBot.AppId
            : storedAppId.Trim();
        var secretSource = QqBotCredentials.SecretSource(storedSecretCipher, _options.QqBot.AppSecret);

        // 官方通道只在 qq.driver=official 时注册 —— 没注册就是"没接入"，不是"断线"
        var channel = _channels.FirstOrDefault(
            c => string.Equals(c.Platform, platform, StringComparison.OrdinalIgnoreCase));

        // 配额余量：只问主人私聊那一条。owner 未绑定（或读不到）时**整块为 null**，
        // 客户端据此不渲染配额卡 —— 没有目标，谈"这个会话还剩多少"没有意义。
        object? quota = null;
        if (!string.IsNullOrWhiteSpace(owner))
        {
            var snapshot = await _quota
                .GetQuotaAsync($"{platform}:p{owner}", ct)
                .ConfigureAwait(false);

            if (snapshot is not null)
            {
                quota = new
                {
                    // 三层闸门的**生效值**（已归一化：0 就是"那层关着"，客户端照原样显示）
                    perTargetPerMinute = snapshot.PerTargetPerMinute,
                    perTargetPerDay = snapshot.PerTargetPerDay,
                    burst = snapshot.Burst,

                    // 明细：只有主人私聊一条。sessionId 打码（与 owner.openId 同口径）——
                    // 它是给人认位置的，不是给程序当键用的
                    targets = new[]
                    {
                        new
                        {
                            sessionId = $"{platform}:p{QqBotOwnerBinding.Mask(owner)}",
                            sentToday = snapshot.SentToday,
                            remainingToday = snapshot.RemainingToday,
                            remainingThisMinute = snapshot.RemainingThisMinute,
                            burstAvailable = snapshot.BurstAvailable,
                            nextSendInSeconds = Math.Round(snapshot.NextSendIn.TotalSeconds, 1),
                            nextSendAt = snapshot.NextSendAt,
                            dailyExhausted = snapshot.IsDailyExhausted,
                        },
                    },
                };
            }
        }

        return new
        {
            platform,
            driver = _options.QqDriver,
            official = _options.UseOfficialQq,

            // 三态：没接入（未注册）/ 已接入但断线 / 已连接。客户端据此决定提示哪一句
            available = channel is not null,
            connected = channel?.IsConnected ?? false,

            // configured 是**运行时真值**（进程里那把是否齐），与 secretSource 不是一回事：
            // 客户端刚保存完、还没重启时，source 已经是 db，而 configured 仍是旧进程的值 ——
            // 这个差异正是页面上那句"需要重启服务端生效"的依据。
            configured = _options.QqBot.IsConfigured,
            appId = QqBotOwnerBinding.Mask(effectiveAppId),
            hasSecret = secretSource != QqBotCredentials.SourceNone,
            secretSource,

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
            quota,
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
    private readonly QqBotOwnerMigration _ownerMigration;

    public BindQqBotOwnerAction(QqBotOwnerBinding binding, QqBotOwnerMigration ownerMigration)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(ownerMigration);

        _binding = binding;
        _ownerMigration = ownerMigration;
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

        // 主人绑定成功 = 旧主人（QQ 号）与新主人（openid）的对应关系第一次确定下来。
        // 这就是 B6.5 私聊自动迁移的唯一触发点：`qq:p<旧QQ号>` → `qqbot:p<新openid>`。
        // 群聊不迁移（群号与 group_openid 无映射，见方案 §4 B6.5）。
        // ⚠️ 迁移的任何失败都只记 Warning，**绝不影响绑定结果** —— 绑不绑得上与历史搬没搬完是两件事。
        var migration = await _ownerMigration
            .TryMigrateOwnerPrivateChatAsync(openId, ct)
            .ConfigureAwait(false);

        return new
        {
            platform = QqBotOwnerBinding.Platform,
            ownerId = QqBotOwnerBinding.Mask(openId),
            bound = true,
            effective = "immediate",
            // 回显迁移结论（NoLegacyOwner / NoLegacyChat 是常态，不是错误）
            migration = new
            {
                outcome = migration.Outcome.ToString(),
                migrated = migration.Result is not null,
                reason = migration.Reason,
            },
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

/// <summary>
/// 写 QQ 官方平台的 AppID / AppSecret（B8，2026-12-13 用户要求）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这条路必须有</b>：用户的原话是「QQ 是核心平台，不能算作第三方，你在现有合适的 tab 页里
/// 加上配置 AppID/Secret 的 UI」。而在那之前凭据只有服务器 YAML（<c>qqbot.appId</c>）与环境变量
/// （<c>ZIPPER_QQBOT_APPID</c> / <c>ZIPPER_QQBOT_SECRET</c>）两条来源 —— 换一套机器人就得进服务器
/// 改文件、重启，客户端上**没有任何入口**。方案 §6.1 里的 <c>setQqBotConfig</c> 一直是缺的那块。
/// </para>
/// <para>
/// <b>payload</b>：<c>{ appId?, appSecret? }</c>，两个都可省：省了（或给空串）= <b>不改</b>，
/// 与 <c>saveMailAccount</c>「空就保留旧密文」同一个口径 —— 轮换 secret 时不该要求把 AppID
/// 也重打一遍，反之亦然。
/// </para>
/// <para>
/// <b>落库口径</b>（细节见 <see cref="QqBotCredentials"/>）：AppID 明文存进
/// <see cref="QqBotCredentials.AppIdKey"/>；AppSecret **必须** <see cref="ISecretProtector.Protect"/>
/// 之后才存进 <see cref="QqBotCredentials.AppSecretCipherKey"/> —— 对齐 LLM key / 抖音 token 的做法，
/// **明文永不落库、永不回显、永不进日志**（审计只记"改没改"，不记值）。
/// </para>
/// <para>
/// <b>为什么 <c>effective = "restart"</c></b>：AppID / AppSecret 是**装配期**参数 ——
/// <c>QqBotChannel</c> 的鉴权链（token 端点 / 网关 / API 客户端）在容器构建时就按那份快照算好了，
/// 运行中换掉凭据不会让已经建立的长连接改头换面。热换当然做得出来（重建通道），
/// 但那是在运行中换一条已认证的连接，代价与风险都比"重启一下"高 —— 所以这里明说 <c>restart</c>，
/// 页面就照这句话提示用户。
/// </para>
/// </remarks>
public sealed class SetQqBotConfigAction : IApiAction
{
    /// <summary>没有用户体系，审计主体固定成"经 HTTP 配置的客户端"（与 setApiKey 同口径）。</summary>
    private const string Actor = "http-client";

    private readonly IRuntimeSettingsStore _settings;
    private readonly ISecretProtector _protector;
    private readonly IConfigStore _configs;
    private readonly ServerOptions _options;
    private readonly ILogger _logger;

    public SetQqBotConfigAction(
        IRuntimeSettingsStore settings,
        ISecretProtector protector,
        IConfigStore configs,
        ServerOptions options,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(configs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _protector = protector;
        _configs = configs;
        _options = options;
        _logger = logger;
    }

    public string Name => "setQqBotConfig";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new ApiException(
                ApiResponse.BadRequest,
                "payload 需要 appId / appSecret（两者都可省：省了 = 不改）。");
        }

        var appIdInput = PayloadReader.GetString(payload, "appId")?.Trim();
        var secretInput = PayloadReader.GetString(payload, "appSecret")?.Trim();

        var storedAppId = await _settings
            .GetAsync(QqBotCredentials.AppIdKey, ct)
            .ConfigureAwait(false);
        var storedCipher = await _settings
            .GetAsync(QqBotCredentials.AppSecretCipherKey, ct)
            .ConfigureAwait(false);

        // 空输入 = 不改：先看库，库里没有再看引导配置（环境变量 / YAML）——
        // 老部署早把 AppID 写在服务器上，这里不该因为它"库里没存过"就判成"没有已有值"。
        var effectiveAppId = string.IsNullOrWhiteSpace(appIdInput)
            ? (string.IsNullOrWhiteSpace(storedAppId) ? _options.QqBot.AppId : storedAppId.Trim())
            : appIdInput;

        var secretChanged = !string.IsNullOrWhiteSpace(secretInput);
        var secretSource = secretChanged
            ? QqBotCredentials.SourceDatabase
            : QqBotCredentials.SecretSource(storedCipher, _options.QqBot.AppSecret);

        if (string.IsNullOrWhiteSpace(effectiveAppId))
        {
            throw new ApiException(
                ApiResponse.BadRequest,
                "appId 不能为空：库里还没有存过 AppID（也没有环境变量 / YAML 兜底）。" +
                "AppID 在 QQ 开放平台 → 机器人 → 开发设置 里，形如 10201234567。");
        }

        if (secretSource == QqBotCredentials.SourceNone)
        {
            // 首次配置必须两个一起给：只存一个 AppID 的话，服务端重启后照样起不来，
            // 而界面上会显示"已保存" —— 那种"存上了但没配好"的中间态最难查。
            throw new ApiException(
                ApiResponse.BadRequest,
                "appSecret 不能为空：库里还没有存过 AppSecret（也没有环境变量兜底）。" +
                "首次配置请把 AppID 与 AppSecret 一起填；之后留空 = 不改。");
        }

        // ⚠️ 只有**用户真的填了** AppID 才写库：空输入时 effectiveAppId 可能来自环境变量 / YAML，
        // 把它顺手抄进库就等于给绑定配置"钉了钉子" —— 以后运维改环境变量会被库里那份压住，
        // 而界面上并没有任何地方说"这个值已经存进库了"。
        var appIdChanged = !string.IsNullOrWhiteSpace(appIdInput)
            && !string.Equals(
                effectiveAppId,
                string.IsNullOrWhiteSpace(storedAppId) ? null : storedAppId.Trim(),
                StringComparison.Ordinal);

        if (appIdChanged)
        {
            // AppID **明文**存：它是机器人的公开身份，不是密钥（见 QqBotCredentials 的说明）
            await _settings
                .SetAsync(QqBotCredentials.AppIdKey, effectiveAppId!, ct)
                .ConfigureAwait(false);
        }

        if (secretChanged)
        {
            // 明文只在这一行存在：落库前立刻加密，之后整个系统只见密文
            await _settings
                .SetAsync(QqBotCredentials.AppSecretCipherKey, _protector.Protect(secretInput!), ct)
                .ConfigureAwait(false);
        }

        if (appIdChanged || secretChanged)
        {
            // 审计只记"谁动了哪一项"，**绝不记值**（AppID 也不记：日志口径比状态接口更松没道理）
            await _configs
                .AppendAuditAsync(
                    secretChanged ? "setQqBotConfig(+secret)" : "setQqBotConfig",
                    Actor,
                    "qqbot",
                    ct)
                .ConfigureAwait(false);
        }

        _logger.Information(
            "QQ 官方平台凭据已更新：appId={AppIdState} secret={SecretState}（重启服务端后生效）",
            appIdChanged ? "已更新" : "未变",
            secretChanged ? "已更新" : "未变");

        // 出参：appId 明文（客户端要回显在输入框里）、secret **永不回显**、effective 说明生效时机
        return new
        {
            appId = effectiveAppId,
            hasSecret = true,
            effective = "restart",
        };
    }
}
