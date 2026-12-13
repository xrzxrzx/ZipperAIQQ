using ZipperAIQQ.Agent.Security;

namespace ZipperAIQQ.Server.Access;

/// <summary>
/// 人员与名单的**存储键**（S3-C 平台化）。
/// </summary>
/// <remarks>
/// <para>
/// 新键一律带平台：<c>access.{platform}.{owner|admins|whitelist|blacklist}</c>。
/// 旧键（单平台时代，无平台段）**只读不写**：读不到新键时回落到旧键（等价于 <c>qq</c>），
/// 这样老配置不需要迁移动作，也不会因为一次升级丢掉主人 / 管理员 / 名单。
/// </para>
/// <para>
/// 为什么不用「旧键 + 平台后缀」而是「新前缀」：<c>owner.userId</c> 这种旧键本身没有平台语义，
/// 强行拼后缀会造出 <c>owner.userId.douyin</c> 这种歧义键；统一成 <c>access.*</c> 更容易一眼看出来。
/// </para>
/// <para>
/// <b>新平台（<c>qqbot</c>）不需要任何额外分支</b>：键本来就按平台泛化，
/// <c>access.qqbot.owner</c> / <c>access.qqbot.whitelist</c> 天然成立；
/// 而 <see cref="HasLegacyKeys"/> 只对 <see cref="DefaultPlatform"/> 成立，
/// 所以官方平台**不会**误读 NapCat 时代的旧键，也不会把 QQ 号写进 openid 的槽位。
/// 这里只登记平台标识常量，避免各处写字面量。
/// </para>
/// </remarks>
public static class AccessKeys
{
    /// <summary>默认平台（缺省参数、旧配置的归属）。**不等于"唯一平台"**：它只回答"旧键属于哪个平台"。</summary>
    public const string DefaultPlatform = "qq";

    /// <summary>QQ 官方机器人平台的标识（与 <see cref="DefaultPlatform"/> 并存，过渡期两个平台都有数据）。</summary>
    /// <remarks>
    /// 取值直接引 <see cref="ToolPlatforms.QqBotId"/>：平台标识只许有一处定义，
    /// 两边各写一份字面量迟早漂成 <c>qqbot</c> / <c>qq-bot</c> 两种。
    /// </remarks>
    public const string QqBotPlatform = ToolPlatforms.QqBotId;

    /// <summary>抖音的平台标识（键前缀里的平台段用同一个常量）。</summary>
    public const string DouyinPlatform = ToolPlatforms.DouyinId;

    // ── 旧键：只读兼容（写永远写新键）──
    public const string LegacyOwnerKey = "owner.userId";
    public const string LegacyOwnerNameKey = "owner.nickname";
    public const string LegacyAdminsKey = "access.admins";
    public const string LegacyWhitelistKey = "access.whitelist";
    public const string LegacyBlacklistKey = "access.blacklist";
    public const string LegacyFilterModeKey = "access.filterMode";
    public const string LegacyFilterEntriesKey = "access.filterEntries";

    /// <summary>主人账号。</summary>
    public static string Owner(string platform) => $"access.{Normalize(platform)}.owner";

    /// <summary>主人昵称（只用于显示）。</summary>
    public static string OwnerName(string platform) => $"access.{Normalize(platform)}.ownerNickname";

    /// <summary>管理员列表（逗号分隔）。</summary>
    public static string Admins(string platform) => $"access.{Normalize(platform)}.admins";

    /// <summary>消息白名单（逗号分隔的 <c>{platform}:{g|p}id</c>）。</summary>
    public static string Whitelist(string platform) => $"access.{Normalize(platform)}.whitelist";

    /// <summary>消息黑名单。</summary>
    public static string Blacklist(string platform) => $"access.{Normalize(platform)}.blacklist";

    /// <summary>显式模式键（H-1：Whitelist / Blacklist）。</summary>
    public static string Mode(string platform) => $"access.{Normalize(platform)}.mode";

    /// <summary>单份名单键（H-1）。</summary>
    public static string Entries(string platform) => $"access.{Normalize(platform)}.entries";

    /// <summary>
    /// 主人放行清单（<c>qqbot</c> 专用）：主人**允许放行的群**，值是 group_openid 数组。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么需要它：NapCat 时代「主人的群」是**扫出来的**（群列表 + 群成员列表），
    /// 而官方平台的好友 / 群列表 / 群成员实测全 404 / 400（见 B0 执行手册 §3.5），
    /// 自动扫描这条路根本不存在 ⇒ 只能由客户端**手工点选**并落库（G3 / B3）。
    /// </para>
    /// <para>
    /// 存储形态与其它名单一致（逗号分隔）：openid 是十六进制串，不含逗号，不需要 JSON 转义。
    /// 该键**没有历史版本**，所以不存在旧键回退（<c>qq</c> 也没这个键）。
    /// </para>
    /// </remarks>
    public static string ScopeGroups(string platform) => $"access.{Normalize(platform)}.scopeGroups";

    /// <summary>规范化平台名（空 → <see cref="DefaultPlatform"/>，统一小写）。</summary>
    public static string Normalize(string? platform) =>
        string.IsNullOrWhiteSpace(platform) ? DefaultPlatform : platform.Trim().ToLowerInvariant();

    /// <summary>这是否是"旧键适用的平台"（只有 <c>qq</c> 才有旧键可回退）。</summary>
    public static bool HasLegacyKeys(string platform) =>
        string.Equals(Normalize(platform), DefaultPlatform, StringComparison.Ordinal);
}
