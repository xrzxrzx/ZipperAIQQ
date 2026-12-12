using Microsoft.Extensions.Hosting;
using Serilog;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Contacts;

/// <summary>
/// 主人放行范围（问题记录 #22）：主人私聊 + **主人所在的每个群**，**按平台分别计算**。
/// </summary>
public interface IOwnerScope
{
    /// <summary>当前放行的会话（<c>qq:p123</c> / <c>qq:g456</c> / <c>douyin:g…</c>）。</summary>
    IReadOnlyCollection<string> Current { get; }

    /// <summary>重新解析并写入过滤器；失败保留上一次结果。</summary>
    Task RefreshAsync(CancellationToken ct = default);
}

/// <summary>
/// 解析主人放行范围，周期性刷新并写入 <see cref="IChatFilter"/>。
/// </summary>
/// <remarks>
/// <para>
/// 为什么是后台服务而不是启动时算一次：解析需要平台通道在线（群列表 + 群成员），
/// 而通道连接是异步的 —— 启动时算大概率拿不到，得能重试。
/// </para>
/// <para>
/// 为什么失败只降级到私聊：查询群成员失败不等于"主人被拉黑了"，
/// 但也不能因此让主人一条消息都收不到；私聊放行不依赖任何查询。
/// </para>
/// <para>
/// S3-C（决策四）起**按平台**：每个平台有自己的主人、自己的群、自己的放行集合。
/// 某个平台查询失败只影响该平台，其他平台照常。
/// </para>
/// <para>
/// 开销控制：群成员列表逐个查，超过 <see cref="MaxGroupsToInspect"/> 个群时只查前 N 个并记日志。
/// 成功后 10 分钟刷新一次，失败 60 秒后重试。
/// </para>
/// <para>
/// <b>平台差异（B3）</b>：<c>qqbot</c>（官方平台）没有群列表也没有群成员列表
/// （实测 400 / 404，B0 §3.5），所以读**手工放行清单** <c>access.qqbot.scopeGroups</c>；
/// 其余平台（今天的抖音）仍是"扫群列表 + 群成员"。两条路径都遵守同一条底线：
/// **算不出来就只放行主人私聊**。
/// </para>
/// <para>
/// <b>B6（2026-12-12）</b>：NapCat 下线后 <c>qq</c> 平台**不再参与遍历** ——
/// 它既没有通道也没有目录，历史 <c>qq:</c> 会话只读。见 <see cref="IsRetiredPlatform"/>。
/// </para>
/// </remarks>
public sealed class OwnerScopeResolver : BackgroundService, IOwnerScope
{
    /// <summary>一次解析最多检查多少个群（防止几百个群时每分钟上百次 API 调用）。</summary>
    private const int MaxGroupsToInspect = 50;

    private static readonly TimeSpan SuccessInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(60);

    private readonly IRuntimeSettingsStore _settings;
    private readonly IContactDirectoryRegistry _directories;
    private readonly IChatFilter _filter;
    private readonly ILogger _logger;

    private volatile IReadOnlyCollection<string> _current = [];
    private volatile bool _groupsResolved;

    public OwnerScopeResolver(
        IRuntimeSettingsStore settings,
        IContactDirectoryRegistry directories,
        IChatFilter filter,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(directories);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _directories = directories;
        _filter = filter;
        _logger = logger;
    }

    public IReadOnlyCollection<string> Current => _current;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var allow = new List<string>();
        var allResolved = true;

        foreach (var platform in _directories.Platforms)
        {
            ct.ThrowIfCancellationRequested();

            var directory = _directories.For(platform);
            if (directory is null)
            {
                continue;
            }

            // qq（NapCat）已归档（B6）：即便有人手工把它的目录塞进注册表也不遍历 ——
            // 那条"扫群列表 + 群成员"的路只会对着一个不存在的通道抛 ChannelUnavailable，
            // 把整轮刷新拖进 60 秒重试分支。历史 qq: 会话保持只读，放行范围不再为它计算。
            if (IsRetiredPlatform(platform))
            {
                _logger.Debug("主人放行范围：跳过已归档平台 {Platform}（NapCat / OneBot 已下线）", platform);
                continue;
            }

            string? owner;
            try
            {
                owner = (await AccessSettings.GetOwnerAsync(_settings, platform, ct)
                    .ConfigureAwait(false))?.Trim();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                allResolved = false;
                _logger.Warning(ex, "读取 {Platform} 平台的主人失败，本次不更新该平台放行范围", platform);
                continue;
            }

            var platformAllow = new List<string>();
            if (!string.IsNullOrWhiteSpace(owner))
            {
                // 黑名单优先：被显式拉黑的会话不再进「主人放行」，免得 UI 显示"已放行"但实际被拦
                var blacklist = _filter.Blacklist(platform);
                bool IsBlacklisted(string sessionId) =>
                    blacklist.Any(pattern => ChatFilter.IsMatch(pattern, sessionId));

                var ownerPrivate = $"{platform}:p{owner}";
                if (!IsBlacklisted(ownerPrivate))
                {
                    platformAllow.Add(ownerPrivate);
                }

                // 两条路径的差别只有"主人的群从哪来"：
                //  · qqbot（官方）→ 读手工放行清单（平台根本没给群成员接口）
                //  · 其余平台（抖音）→ 扫群列表 + 群成员
                bool scopeResolved;
                if (UsesManualAllowList(platform))
                {
                    var (resolved, listedCount) = await AddAllowListedGroupsAsync(
                            platform, platformAllow, IsBlacklisted, ct)
                        .ConfigureAwait(false);
                    scopeResolved = resolved;

                    // B3 追加（2026-12-12）：手工清单**非空**时，把该平台切成"群聊只在清单内"。
                    // 不加这一步，清单只是「额外放行」（ChatFilter 里白/黑名单都空时等于全放行），
                    // 清单就成了装饰品 —— A-13「清单外的群不回」根本无从落地。
                    // 清单为空则**不开**：迁移后立刻可用，不至于"一条群消息都收不到"。
                    //
                    // P1-1b 修正：判据是**清单非空**（读到的条数），不是「清单里能放行的群数」。
                    // 旧写法用 platformAllow 的增量，而那个增量已经被黑名单剔过一遍 ——
                    // 清单里的群全被拉黑时计数为 0 → ScopeOnly 翻成 false → **其余所有群全放行**。
                    // 方向反了：黑名单只该让那几个群更严，不该顺手把整个世界放开。
                    // 黑名单的影响**只**体现在 AlwaysAllow（被拉黑的群不进放行集合），不改这个开关。
                    // 清单读失败（resolved=false）时**不动**开关，保留上一轮的值（与"失败保留上一次结果"同口径）。
                    if (resolved)
                    {
                        _filter.UpdateScopeOnly(platform, listedCount > 0);
                    }
                }
                else
                {
                    scopeResolved = await AddOwnerGroupsByMembershipAsync(
                            directory, platform, owner, platformAllow, IsBlacklisted, ct)
                        .ConfigureAwait(false);
                }

                // ⚠️ 逐平台失败必须汇进 allResolved（2026-12-12 复检抓到的回归）：
                // 上一版重写这段时漏了这一句，`scopeResolved` 于是成了"赋了值没人读"的死变量 ——
                // 后果是某平台解析失败时 `_groupsResolved` 仍是 true，重试节拍从 60 秒退化成 10 分钟
                // （启动时通道还没连上 → 主人的群身份最长错 10 分钟，且一条日志都不报）。
                // 两条路径都要汇，所以放在分支外。
                if (!scopeResolved)
                {
                    allResolved = false;
                }
            }

            // 先写入该平台，再继续下一个：一个平台失败不影响另一个（决策四）
            _filter.UpdateAlwaysAllow(platform, platformAllow);
            allow.AddRange(platformAllow);
        }

        _groupsResolved = allResolved;
        Apply(allow);
    }

    /// <summary>
    /// 该平台的"主人的群"是否只能靠**手工放行清单**（官方平台：没有群列表 / 群成员列表）。
    /// </summary>
    /// <remarks>
    /// 这里按平台标识分支是**不得已**：目录能力（<c>IContactDirectory</c>）由通道实现，
    /// 它没有"我支持扫描群成员吗"这种能力声明，而通道层不归本批次改。
    /// 平台名一律引常量 <see cref="AccessKeys.QqBotPlatform"/>，别处不再写字面量。
    /// </remarks>
    private static bool UsesManualAllowList(string platform) =>
        string.Equals(platform, AccessKeys.QqBotPlatform, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 这个平台是否**已归档、不再参与遍历**（今天只有 <c>qq</c>：NapCat / OneBot 已下线，B6）。
    /// </summary>
    /// <remarks>
    /// 引 <see cref="AccessKeys.DefaultPlatform"/> 而不是写字面量：那是"旧键归属的平台"，
    /// 正是这里要跳过的那个。历史会话与旧键仍可读，只是不再为它算放行范围。
    /// </remarks>
    private static bool IsRetiredPlatform(string platform) =>
        string.Equals(platform, AccessKeys.DefaultPlatform, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 读 <c>access.{platform}.scopeGroups</c> 并折成会话 ID（<c>qqbot:g&lt;openid&gt;</c>）。
    /// </summary>
    /// <returns>
    /// <c>Resolved</c>：<c>true</c> = 读到（含"空清单"）；<c>false</c> = 读失败，本轮只保证主人私聊。
    /// <c>ListedCount</c>：清单里的**原始条数**（黑名单剔除**之前**）——
    /// 「群聊只在清单内」的开关就按它判，见调用处的说明。
    /// </returns>
    /// <remarks>
    /// 清单为空**不是失败**：它表示"还没放行任何群"，而主人的群服务端本来就无从得知 ——
    /// 这正是"失败/未配置只降级到私聊"的原有精神在新平台上的形态。
    /// </remarks>
    private async Task<(bool Resolved, int ListedCount)> AddAllowListedGroupsAsync(
        string platform,
        List<string> platformAllow,
        Func<string, bool> isBlacklisted,
        CancellationToken ct)
    {
        try
        {
            var scopeGroups = await AccessSettings
                .GetScopeGroupsAsync(_settings, platform, ct)
                .ConfigureAwait(false);

            foreach (var groupOpenId in scopeGroups)
            {
                ct.ThrowIfCancellationRequested();

                // 黑名单优先：清单里被显式拉黑的群不进「主人放行」（与扫群那条路径同一口径）
                var groupSession = $"{platform}:g{groupOpenId}";
                if (!isBlacklisted(groupSession))
                {
                    platformAllow.Add(groupSession);
                }
            }

            if (scopeGroups.Count == 0)
            {
                _logger.Debug(
                    "{Platform}：主人放行清单为空，只放行主人私聊（群需在客户端逐群放行）",
                    platform);
            }

            return (true, scopeGroups.Count);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "{Platform}：读取主人放行清单失败，本次只保证主人私聊放行", platform);
            return (false, 0);
        }
    }

    /// <summary>
    /// 扫群路径（今天由**抖音**使用）：扫群列表 + 群成员，找出主人所在的群。
    /// </summary>
    /// <remarks>
    /// 这条实现原本是 NapCat（<c>qq</c>）的默认路径，B6 之后 NapCat 已归档、不再进目录表，
    /// 于是它只服务"平台给了群列表 / 群成员列表"的通道（今天的抖音 sidecar）。
    /// </remarks>
    /// <returns><c>true</c> = 扫描完成；<c>false</c> = 中途失败，本轮只保证主人私聊。</returns>
    private async Task<bool> AddOwnerGroupsByMembershipAsync(
        Channel.IContactDirectory directory,
        string platform,
        string owner,
        List<string> platformAllow,
        Func<string, bool> isBlacklisted,
        CancellationToken ct)
    {
        try
        {
            var groups = await directory.GetGroupsAsync(ct).ConfigureAwait(false);
            if (groups.Count > MaxGroupsToInspect)
            {
                _logger.Information(
                    "{Platform}：群数量 {Total} 超过上限 {Max}，只检查前 {Max} 个",
                    platform, groups.Count, MaxGroupsToInspect, MaxGroupsToInspect);
            }

            foreach (var group in groups.Take(MaxGroupsToInspect))
            {
                ct.ThrowIfCancellationRequested();

                var groupSession = $"{platform}:g{group.GroupId}";
                if (isBlacklisted(groupSession))
                {
                    continue;
                }

                var members = await directory.GetGroupMembersAsync(group.GroupId, ct).ConfigureAwait(false);
                if (members.Any(m => string.Equals(m.UserId, owner, StringComparison.Ordinal)))
                {
                    platformAllow.Add(groupSession);
                }
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "{Platform}：解析主人所在群失败，本次只保证主人私聊放行（群里可能仍会被名单过滤）",
                platform);
            return false;
        }
    }

    private void Apply(IReadOnlyCollection<string> allow)
    {
        var before = _current;
        _current = allow;

        if (!before.SequenceEqual(allow, StringComparer.OrdinalIgnoreCase))
        {
            _logger.Information("主人放行范围已更新：{Count} 个会话", allow.Count);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _groupsResolved = false;
                _logger.Warning(ex, "刷新主人放行范围失败");
            }

            var delay = _groupsResolved ? SuccessInterval : RetryInterval;
            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
