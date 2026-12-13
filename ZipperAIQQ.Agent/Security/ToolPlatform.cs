namespace ZipperAIQQ.Agent.Security;

/// <summary>
/// 工具**适用的平台**（决策五 / S3-D）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么要这个：工具有三类 —— 通用（文件、搜索、记忆）、需适配（发消息、查历史）、平台专用（戳一戳、表情）。
/// 现在按名字一刀切，抖音接入后会出现"给抖音发戳一戳"这种事：模型以为能做，平台根本不懂。
/// </para>
/// <para>
/// 用**声明 + 过滤**而不是工具内部 <c>if (platform == "qq")</c>：分支散在每个工具里，
/// 新平台一加就得挨个翻一遍；声明集中在一张表里，漏标也只需改一行。
/// </para>
/// </remarks>
[Flags]
public enum ToolPlatform
{
    /// <summary>不属于任何平台（等价于"哪儿都不能用"，正常不该出现）。</summary>
    None = 0,

    /// <summary>QQ 的 **NapCat / OneBot 11 语义**（<c>qq</c>）—— **已归档**（B6 2026-12-12）。</summary>
    /// <remarks>
    /// ⚠️ 这里说的是**协议语义**，不是"QQ 这个 App"：NapCat 才给得出戳一戳 / 改签名 / 任意 API 调用。
    /// 官方 QQ 机器人平台是另一个标识（<see cref="QqBot"/>），B6 之后**只剩它**。
    /// <para>
    /// 这个位**必须保留**：库里还有 <c>qq:p…</c> / <c>qq:g…</c> 的历史会话，按平台判可见性 /
    /// 显示名 / 权限时它还得解析得出（NapCat-OneBot通道归档.md §四 第 2 条：取回归档代码时要指回这里）。
    /// 但**没有任何工具**声明它了。
    /// </para>
    /// </remarks>
    Qq = 1 << 0,

    /// <summary>抖音（sidecar 接入后才有）。</summary>
    Douyin = 1 << 1,

    /// <summary>QQ **官方机器人平台**（<c>qqbot</c>，openid 身份）。</summary>
    /// <remarks>
    /// 与 <see cref="Qq"/> 是**两个平台、不是同一个平台的两个名字**：官方平台没有好友列表 / 群成员列表、
    /// 没有戳一戳 / 改签名 / 任意 API 调用（B0 实测 §3.5），所以 <see cref="Qq"/> 专有工具在它上面必须自动消失。
    /// B6 之后它是**唯一在跑的 QQ 平台**。
    /// </remarks>
    QqBot = 1 << 2,

    /// <summary>通用：所有平台都能用（默认值）。</summary>
    /// <remarks>
    /// ⚠️ 这是「**不限定平台**」的哨兵值，不是"这几个平台的位组合"：
    /// 加平台位时**它也要跟着加**（<c>ToolPlatformMatrixTests</c> 有用例钉住这一点），
    /// 否则新平台上的通用工具会因为"没登记"而全部消失。
    /// </remarks>
    All = Qq | Douyin | QqBot,
}

/// <summary>平台标识与 <see cref="ToolPlatform"/> 之间的转换。</summary>
/// <remarks>
/// 平台字符串只有一处定义（<c>qq</c> / <c>douyin</c> / <c>qqbot</c>），与 <c>ChatRef.Platform</c>、<c>AccessKeys</c> 同口径。
/// 别处要用一律引这里的常量，不写字面量。
/// </remarks>
public static class ToolPlatforms
{
    /// <summary>QQ 的平台标识（NapCat / OneBot 11 语义）。</summary>
    public const string QqId = "qq";

    /// <summary>抖音的平台标识。</summary>
    public const string DouyinId = "douyin";

    /// <summary>QQ 官方机器人平台的标识（openid 身份；与 <see cref="QqId"/> 并存）。</summary>
    public const string QqBotId = "qqbot";

    /// <summary>
    /// 已登记平台的**全表**：标识 + 标志位。**唯一出处** ——
    /// 展示层（平台标签）与筛选层（按平台分组）都遍历它，别处不再写 <c>if/else</c> 链。
    /// </summary>
    /// <remarks>
    /// 加新平台时只改三处：本表、<see cref="Parse"/> 的 <c>switch</c>、<see cref="ToolPlatform.All"/>。
    /// 忘了并进 <see cref="ToolPlatform.All"/> 会被 <c>ToolPlatformMatrixTests</c> 拦下。
    /// </remarks>
    public static readonly IReadOnlyList<(string Id, ToolPlatform Flag)> Known =
    [
        (QqId, ToolPlatform.Qq),
        (DouyinId, ToolPlatform.Douyin),
        (QqBotId, ToolPlatform.QqBot),
    ];

    /// <summary>未登记 / 空平台的展示名。</summary>
    public const string UnknownLabel = "未知平台";

    /// <summary>
    /// 把平台字符串转成标志位。
    /// </summary>
    /// <remarks>
    /// <b>未知平台 → <see cref="ToolPlatform.None"/></b>：这时只有"通用工具"（声明为 <see cref="ToolPlatform.All"/>）能用，
    /// 平台专用工具一律不出现。宁可少给，也不要让模型调用一个平台根本不懂的能力
    /// （它会把失败当成功，然后对用户说"戳好了"）。
    /// <para>
    /// 大小写不敏感（<c>QQBOT</c> 也认），与 <c>AccessKeys.Normalize</c> 同口径。
    /// </para>
    /// </remarks>
    public static ToolPlatform Parse(string? platform) => platform?.Trim().ToLowerInvariant() switch
    {
        QqId => ToolPlatform.Qq,
        DouyinId => ToolPlatform.Douyin,
        QqBotId => ToolPlatform.QqBot,
        _ => ToolPlatform.None,
    };

    /// <summary>
    /// 把标志位拆成**平台标识**列表（供 wire 契约 / 客户端分组用，顺序与 <see cref="Known"/> 一致）。
    /// </summary>
    /// <remarks>
    /// 遍历 <see cref="Known"/> 而不是逐个 <c>if</c>：这里原本是一串手写 <c>if</c>，
    /// 加 <c>qqbot</c> 的时候就漏翻了 —— "加平台忘了同步 N 处"这种债，用一张表遍历掉最省心。
    /// </remarks>
    public static IReadOnlyList<string> IdsOf(ToolPlatform platforms)
    {
        var ids = new List<string>(Known.Count);
        foreach (var (id, flag) in Known)
        {
            if ((platforms & flag) != 0)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>
    /// 平台的**展示名**（提示词与 UI 共用这一份，免得两套文案漂开）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 口径：<c>qq</c>（已归档的 NapCat）与 <c>qqbot</c>（官方）**对用户都是「QQ」**，
    /// 官方平台多一层括号注记 —— 两者的账号 id 完全不同（QQ 号 vs 32 位 openid），
    /// 模型若把两者当成同一个"QQ 号"就会说错话，所以留一个可区分的写法。
    /// 文案对 <c>qq</c> **一个字都不改**：历史会话标题还在用它。
    /// </para>
    /// <para>
    /// 未登记平台原样返回（保持可读，不硬编造）；空值给「未知平台」。
    /// </para>
    /// </remarks>
    public static string DisplayName(string? platform) => platform?.Trim().ToLowerInvariant() switch
    {
        null or "" => UnknownLabel,
        QqId => "QQ",
        DouyinId => "抖音",
        QqBotId => "QQ（官方）",
        _ => platform!,
    };

    /// <summary>
    /// 该工具在某个平台上是否可用。
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ <see cref="ToolPlatform.All"/> 表示「**不限定平台**」，不是"这两个平台"：
    /// 它必须对**包括未登记平台在内**的所有平台都成立。
    /// 否则一旦有一个没登记的平台走进来（邮件占位用的 <c>mail</c>、将来别的 sidecar），
    /// <c>All &amp; None == 0</c> 会把**全部工具**判成不可用 —— 连 <c>send_message</c> 都没了，AI 直接哑巴。
    /// </para>
    /// <para>
    /// 这正是"标志位"与"不限定的哨兵值"混用最容易踩的坑：位运算天然会把"全部"算成"没有一个"。
    /// </para>
    /// </remarks>
    public static bool IsAvailable(ToolPlatform declared, string? platform)
    {
        if (declared == ToolPlatform.None)
        {
            // 显式声明"不属于任何平台"：哪儿都不给
            return false;
        }

        if (declared == ToolPlatform.All)
        {
            // 通用工具：任何平台都有（含未登记平台）
            return true;
        }

        // 平台专用：只在自己的平台上出现
        return (declared & Parse(platform)) != 0;
    }
}
