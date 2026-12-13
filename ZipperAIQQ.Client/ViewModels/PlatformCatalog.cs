namespace ZipperAIQQ.Client.ViewModels;

/// <summary>
/// 平台码 ↔ 界面文案（**客户端唯一一份**）。
/// </summary>
/// <remarks>
/// <para>
/// 人员与名单 / 通知 / 工具三页都按这份显示。以前三处各存一份字典，
/// 加平台时漏改一页就会出现「切到抖音、界面还显示 QQ 数据」这类真实事故。
/// </para>
/// <para>
/// 未知平台**原样显示**，不抛异常 —— 服务端先加平台、客户端还没更新时也能用。
/// </para>
/// </remarks>
internal static class PlatformCatalog
{
    /// <summary>
    /// **契约**缺省平台：请求 / 响应里省略 <c>platform</c> 时服务端按 <c>qq</c> 处理（旧键也归它）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 它**不是**"界面上缺省选中哪个平台"（那是 <see cref="ActiveQqPlatform"/>）。
    /// 保留 <c>qq</c> 是因为这是服务端口径、改客户端改不动它；
    /// 它也不再出现在任何下拉候选里 —— <c>qq</c> 通道随 NapCat 归档下线，已不能收发。
    /// </remarks>
    internal const string DefaultPlatform = "qq";

    /// <summary>
    /// 当前**生效**的 QQ 平台（B6 之后 QQ 只有官方通道一条）。
    /// </summary>
    /// <remarks>
    /// 界面上的"缺省选中"与"映射不到时退回哪个平台"都用它：
    /// 退回 <see cref="DefaultPlatform"/>（<c>qq</c>）会让页面一打开就停在一条不能收发的通道上
    /// —— 数据看着还在（历史只读数据照旧能查），但发不出、收不到，比空着更误导。
    /// </remarks>
    internal const string ActiveQqPlatform = "qqbot";

    /// <summary>
    /// 已知平台的展示顺序（未知平台排在后面）。**不含 <c>qq</c>**：它已不能收发，不再是候选。
    /// </summary>
    /// <remarks>
    /// B6（NapCat 下线）之前是 <c>qq</c> → <c>qqbot</c> → <c>douyin</c>，理由是"两个都是 QQ，
    /// 隔开放会让人以为它们不相干"。现在 <c>qq</c> 已经下线，放进候选等于给用户一个点了没反应的选项，
    /// 所以只剩 <c>qqbot</c> → <c>douyin</c>。
    /// <para>
    /// <c>qq</c> 仍留在 <see cref="Labels"/> 里：**历史会话 / 旧配置的显示名**还要能渲染成「QQ」，
    /// 不能因为下拉里没有它就让人看到裸的 <c>qq</c>。
    /// </para>
    /// </remarks>
    internal static readonly string[] KnownOrder = ["qqbot", "douyin"];

    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        // 只用于显示（历史会话 / 旧配置）；不在 KnownOrder 里，所以不会出现在下拉候选
        ["qq"] = "QQ",
        ["qqbot"] = "QQ（官方）",
        ["douyin"] = "抖音",
    };

    /// <summary>规范化平台码：空 → 默认平台，统一小写（与服务端平台规范化同口径）。</summary>
    internal static string Normalize(string? code) =>
        string.IsNullOrWhiteSpace(code) ? DefaultPlatform : code.Trim().ToLowerInvariant();

    /// <summary>平台码 → 界面文案；未知平台原样显示。</summary>
    internal static string LabelOf(string? code)
    {
        var normalized = Normalize(code);
        return Labels.TryGetValue(normalized, out var label) ? label : normalized;
    }

    /// <summary>平台码的排序位次（未知平台排在已知平台之后）。</summary>
    internal static int OrderOf(string? code)
    {
        var normalized = Normalize(code);
        var index = Array.FindIndex(
            KnownOrder,
            known => string.Equals(known, normalized, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? KnownOrder.Length : index;
    }

    /// <summary>
    /// 把一组平台码按 <see cref="KnownOrder"/> 排好（去重、大小写不敏感；未知平台按原顺序排在后面）。
    /// </summary>
    /// <remarks>
    /// 服务端给的顺序是**注册顺序**（<c>ContactDirectoryRegistry.Platforms</c>），与界面想要的顺序不一定一致
    /// （抖音先注册）。下拉候选统一过这一道，免得同一份列表在两个页面里顺序不同。
    /// </remarks>
    internal static List<string> Order(IEnumerable<string> codes)
    {
        ArgumentNullException.ThrowIfNull(codes);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<string>();
        foreach (var code in codes)
        {
            var trimmed = code?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                unique.Add(trimmed);
            }
        }

        // OrderBy 是稳定排序：未知平台之间保持服务端给的相对顺序
        return [.. unique.OrderBy(OrderOf)];
    }
}
