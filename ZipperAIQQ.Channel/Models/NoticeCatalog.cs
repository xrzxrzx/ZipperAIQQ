using ZipperAIQQ.Channel.QqBot;

namespace ZipperAIQQ.Channel.Models;

/// <summary>
/// 通知类型的**平台归属**（决策六 / S3-D）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不拆枚举（已定 Q6）：枚举值参与存储键（<c>notice.reply:{type}</c>）与落库的
/// <c>Notices.NoticeType</c>（INTEGER），拆成两套枚举会动数据兼容；而"这个类型属于哪个平台"
/// 本质是一张**映射表**，加字段就够了。
/// </para>
/// <para>
/// 现状（2026-10-27，S3-E 前置）：<see cref="NoticeType"/> 的 21 个既有类型全部是 QQ / OneBot 语义
/// （戳一戳、入群、群文件…），**追加的 4 个抖音语义类型**（好友申请 / 入群申请 / 成员变化 / 会话同步）
/// 归 <see cref="DouyinPlatform"/>。本表就是"哪些类型属于哪个平台"的唯一真源 ——
/// 「运行与行为」页的分组、开关键的平台段、通知响应的读取口径都从这里推导，
/// **不要在别处再写一份 switch**（两份迟早漂移）。
/// </para>
/// <para>
/// 抖音这 4 个类型的原始类型串（<see cref="IncomingNotice.RawType"/>）由抖音通道实现（当前为 <c>douyin-web-sidecar</c>）决定，
/// 本表**只管平台归属**，不负责 RawType 映射；映射在 S3-E 联调时落地。
/// </para>
/// </remarks>
public static class NoticeCatalog
{
    /// <summary>
    /// QQ 平台标识（与 <c>ChatRef.Platform</c> 同口径）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ **常量名是历史包袱，值已经跟随现役平台**：NapCat / OneBot 11 时代这里是 <c>qq</c>，
    /// B6（2026-12-12）NapCat 下线后 QQ 只剩官方通道，所以值改成 <c>qqbot</c>
    /// （取值直接引 <see cref="QqBotChannel.PlatformName"/>，不写第二份字面量）。
    /// 名字没改：它是"QQ 这一家的平台"的意思，不是"NapCat 那个驱动"。
    /// </para>
    /// <para>
    /// <b>为什么必须跟着改（B7 回归）</b>：通知是从<b>通道</b>来的，B6 之后
    /// <see cref="IncomingNotice.Chat"/> 的平台是 <c>qqbot</c>，而本表还写 <c>qq</c>
    /// ⇒ 客户端按 <c>qq</c> 写 <c>notice.reply:qq:{type}</c>、运行时按 <c>qqbot</c> 读
    /// <c>notice.reply:qqbot:{type}</c>，**用户配的通知开关一条都不生效，且没有任何报错**。
    /// </para>
    /// <para>
    /// 旧键（<c>notice.reply:qq:{type}</c> / 单平台时代的 <c>notice.reply:{type}</c>）
    /// **读得出来**：回退口径在 <c>Server.Notices.NoticeSettings.ReadAsync</c>，别在这里处理。
    /// </para>
    /// </remarks>
    public const string QqPlatform = QqBotChannel.PlatformName;

    /// <summary>抖音平台标识。</summary>
    public const string DouyinPlatform = "douyin";

    /// <summary>某通知类型属于哪个平台。</summary>
    /// <remarks>
    /// 判定口径：**语义属于哪个平台就归哪个平台**（不是"从哪条连接来的"）。
    /// <see cref="NoticeType.Unknown"/> 归 QQ —— 它是从 QQ 事件里兜底出来的，
    /// 且文档明确"原始类型串保留在 <see cref="IncomingNotice.RawType"/>"，排查时看那个。
    /// <para>
    /// ⚠️ 这里的"QQ"是<see cref="QqPlatform"/>（现役 <c>qqbot</c>）：
    /// 开关键的平台段、"运行与行为"页的分组都从这里推导，写错一个平台段就是
    /// "配了不生效"（B7 回归的根因）。
    /// </para>
    /// </remarks>
    public static string PlatformOf(NoticeType type) => type switch
    {
        NoticeType.DouyinFriendRequest
            or NoticeType.DouyinGroupRequest
            or NoticeType.DouyinMemberChanged
            or NoticeType.DouyinSessionSynced
            or NoticeType.DouyinCommentMention => DouyinPlatform,

        _ => QqPlatform,
    };

    /// <summary>某平台上的全部通知类型（供「运行与行为」按平台分组展示）。</summary>
    public static IReadOnlyList<NoticeType> ForPlatform(string platform)
    {
        var target = string.IsNullOrWhiteSpace(platform) ? QqPlatform : platform.Trim().ToLowerInvariant();

        return Enum.GetValues<NoticeType>()
            .Where(type => string.Equals(PlatformOf(type), target, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
