using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Storage.Settings;

using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Server.Config;
namespace ZipperAIQQ.Server.Notices;

/// <summary>
/// 通知响应开关的**唯一读写口径**（键名 / 平台规范化 / 旧键回退）。
/// </summary>
/// <remarks>
/// 以前键拼法散在 API Handler、命令、通知响应三处：加平台或改回退规则时容易只改一处。
/// 现在所有读写都经过这里，<c>GetBehaviorAction</c> 只保留给客户端的展示逻辑。
/// <para>
/// <b>B7 回归与修法</b>：平台标识从 <c>qq</c> 变成 <c>qqbot</c>（NapCat 下线）之后，
/// 键的平台段必须跟着变，否则"配了不生效"且**完全无报错**。
/// 处理口径与 <c>OwnerFeedbackService</c> 的 <c>DefaultTypes</c> 一致：
/// <b>写只写现役键，读沿旧键回退</b> —— 用户已经配过的东西一个都不丢，
/// 但**不再双写**（双写会在旧键里留下第二份真相，日后两边漂移时更难查）。
/// </para>
/// </remarks>
public static class NoticeSettings
{
    /// <summary>
    /// **上一条** QQ 通道的平台标识（NapCat / OneBot 11，B6 归档）：只用于**读**旧键。
    /// </summary>
    /// <remarks>
    /// 取值引 <see cref="ToolPlatforms.QqId"/>：平台标识只许有一处定义。
    /// 它不会出现在任何写入路径里 —— <see cref="WriteAsync"/> 只写现役平台键。
    /// </remarks>
    public const string PreviousQqPlatform = ToolPlatforms.QqId;

    public static string NormalizePlatform(string? platform) =>
        string.IsNullOrWhiteSpace(platform)
            ? NoticeCatalog.QqPlatform
            : platform.Trim().ToLowerInvariant();

    /// <summary>现役平台键：<c>notice.reply:{platform}:{type}</c>（**唯一写入目标**）。</summary>
    public static string Key(string platform, NoticeType type) =>
        $"notice.reply:{NormalizePlatform(platform)}:{type}";

    /// <summary>上一代 QQ 平台键：<c>notice.reply:qq:{type}</c>（**只读回退**，B6 之前的客户端与 <c>/notice</c> 写的就是它）。</summary>
    public static string PreviousChannelKey(NoticeType type) =>
        $"notice.reply:{PreviousQqPlatform}:{type}";

    /// <summary>单平台时代的旧键：<c>notice.reply:{type}</c>（**只读回退**）。</summary>
    public static string LegacyKey(NoticeType type) => $"notice.reply:{type}";

    /// <summary>这个平台是否有"上一代键"可回退（只有 QQ 有旧键）。</summary>
    public static bool HasLegacyKeys(string platform) =>
        string.Equals(NormalizePlatform(platform), NoticeCatalog.QqPlatform, StringComparison.Ordinal);

    /// <summary>字符串值 → 布尔（兼容历史写入的 1/true/True）。</summary>
    public static bool IsOn(string? value) => SettingsValue.IsTrue(value);

    /// <summary>
    /// 读开关：现役平台键优先；读不到时**仅 QQ** 依次回退
    /// 「上一代平台键（<c>qq</c>）」→「单平台时代旧键」。
    /// </summary>
    /// <remarks>
    /// 回退是**惰性**的：只读不写回，用户不会因为一次升级被动改配置。
    /// 三级顺序不能颠倒 —— 先读 <c>qqbot</c> 是因为它才是现役；<c>qq</c> 排在裸键之前，
    /// 是因为 <c>qq</c> 那份更"新"（平台化之后的写入都带平台段，裸键只可能是更早的手工配置）。
    /// </remarks>
    public static async Task<string?> ReadAsync(
        IRuntimeSettingsStore settings,
        string platform,
        NoticeType type,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var value = await settings.GetAsync(Key(platform, type), ct).ConfigureAwait(false);
        if (value is not null)
        {
            return value;
        }

        if (!HasLegacyKeys(platform))
        {
            // 非 QQ 平台没有旧键：抖音的键一直是带平台段的，串过来就是改错了平台
            return null;
        }

        // ② 上一代 QQ 通道（NapCat，`qq`）的键
        value = await settings.GetAsync(PreviousChannelKey(type), ct).ConfigureAwait(false);
        if (value is not null)
        {
            return value;
        }

        // ③ 单平台时代的裸键（`notice.reply:{type}`）
        return await settings.GetAsync(LegacyKey(type), ct).ConfigureAwait(false);
    }

    /// <summary>写开关：**只写现役平台键**，不镜像、不双写旧键。</summary>
    /// <remarks>
    /// 以前 QQ 会额外镜像一份裸键（<c>notice.reply:{type}</c>），为的是"回退到旧版程序时开关不会变空"。
    /// B6 之后那条理由不成立了（NapCat 程序已归档），而镜像反而会**覆盖**我们承诺"原样保留"的旧键
    /// —— 于是改成只写现役键。回退到更老的版本时，它仍能从旧键读到**升级前**的值（非空、不丢）。
    /// </remarks>
    public static async Task WriteAsync(
        IRuntimeSettingsStore settings,
        string platform,
        NoticeType type,
        bool enabled,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await settings
            .SetAsync(Key(platform, type), enabled ? "1" : "0", ct)
            .ConfigureAwait(false);
    }
}
