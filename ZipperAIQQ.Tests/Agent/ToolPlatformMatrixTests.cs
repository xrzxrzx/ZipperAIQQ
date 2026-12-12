using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Tools;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// 平台 × 工具矩阵（B2 / 迁移方案 §4 B2）：
/// 三个平台（<c>qq</c> / <c>qqbot</c> / <c>douyin</c>）× <see cref="ToolCatalog.All"/> 里的每个工具，
/// 逐一断言可见性符合声明。
/// </summary>
/// <remarks>
/// <para>
/// 为什么穷举而不是挑几个名字：漏标一个工具的表现是"新平台上看得见、调不通"——
/// 模型会报告成功，用户等到的是空气。挑名字测永远挑不全，所以这里直接遍历整张表，
/// **新增工具不标平台就会红**。
/// </para>
/// <para>
/// 期望值**不经过** <see cref="ToolPlatforms.Parse"/> / <see cref="ToolPlatforms.IsAvailable"/>：
/// 用一张写死的"平台 → 位"对照表推出来，这样被测代码自己错的时候用例不会跟着一起错。
/// </para>
/// </remarks>
public sealed class ToolPlatformMatrixTests
{
    /// <summary>被测平台：标识 → 期望命中的标志位（写死，不复用生产代码的映射）。</summary>
    private static readonly (string Platform, ToolPlatform Bit)[] Platforms =
    [
        (ToolPlatforms.QqId, ToolPlatform.Qq),
        (ToolPlatforms.QqBotId, ToolPlatform.QqBot),
        (ToolPlatforms.DouyinId, ToolPlatform.Douyin),
    ];

    [Fact]
    public void Matrix_AllTools_VisibilityMatchesDeclaration()
    {
        var mismatches = new List<string>();

        foreach (var item in ToolCatalog.All)
        {
            foreach (var (platform, bit) in Platforms)
            {
                // 通用工具（All = 不限定平台）处处可见；平台专用只在声明的那一位上可见
                var expected = item.Platforms == ToolPlatform.All
                    || (item.Platforms & bit) != 0;

                var actual = ToolCatalog.IsAvailableOn(item.Key, platform);
                if (actual != expected)
                {
                    mismatches.Add(
                        $"{item.Key}（声明 {item.Platforms}）@{platform}：期望 {(expected ? "可见" : "不可见")}，实得 {(actual ? "可见" : "不可见")}");
                }
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public void Matrix_GenericTools_VisibleOnAllThreePlatforms()
    {
        var generic = ToolCatalog.All
            .Where(i => i.Platforms == ToolPlatform.All)
            .Select(i => i.Key)
            .ToList();

        Assert.NotEmpty(generic);

        foreach (var tool in generic)
        {
            foreach (var (platform, _) in Platforms)
            {
                Assert.True(
                    ToolCatalog.IsAvailableOn(tool, platform),
                    $"通用工具 {tool} 在 {platform} 上不该消失");
            }
        }
    }

    [Fact]
    public void Matrix_PlatformSpecificTools_HiddenOnOtherPlatforms()
    {
        var specific = ToolCatalog.All
            .Where(i => i.Platforms is not ToolPlatform.All and not ToolPlatform.None)
            .ToList();

        Assert.NotEmpty(specific);

        foreach (var item in specific)
        {
            foreach (var (platform, bit) in Platforms)
            {
                var expected = (item.Platforms & bit) != 0;
                Assert.True(
                    ToolCatalog.IsAvailableOn(item.Key, platform) == expected,
                    $"{item.Key}（声明 {item.Platforms}）在 {platform} 上的可见性不符");
            }
        }
    }

    /// <summary>
    /// <c>qq</c> 位**不许**再被任何工具声明（B6：NapCat 的三个专有工具随通道一起下线）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 这是原「NapCatOnlyTools_StayInvisibleOnQqBot」的替代：那条断言的对象已经不存在
    /// （<c>query_napcat_api</c> / <c>poke_someone</c> / <c>set_my_signature</c> 全删），
    /// 但"别再往 <c>qq</c> 上挂工具"这条约束仍然有意义 ——
    /// <c>qq</c> 上没有通道，挂上去的工具永远不会有人能调成功，
    /// 而历史 <c>qq:</c> 会话里模型却会看见它（幻觉成功的温床）。
    /// </para>
    /// <para>
    /// 要加官方平台能力，标 <see cref="ToolPlatform.QqBot"/>；要加抖音，标 <see cref="ToolPlatform.Douyin"/>。
    /// </para>
    /// </remarks>
    [Fact]
    public void NoToolDeclaresTheRetiredQqPlatform()
    {
        var qqTools = ToolCatalog.All
            // 通用工具声明的是 All（「不限定平台」的哨兵值，位运算上包含 Qq 位），
            // 它不是"声明了 qq"—— 要排除掉才测得准。
            .Where(i => i.Platforms != ToolPlatform.All && (i.Platforms & ToolPlatform.Qq) != 0)
            .Select(i => i.Key)
            .ToList();

        Assert.Empty(qqTools);

        // 位本身还在（历史会话要能解析），只是没有工具用它
        Assert.Equal(ToolPlatform.Qq, ToolPlatforms.Parse(ToolPlatforms.QqId));
    }

    [Fact]
    public void Matrix_NoToolIsDeclaredAsNone()
    {
        // None = 哪儿都不可见。工具表里出现它一定是笔误，值得一条用例钉住
        var none = ToolCatalog.All
            .Where(i => i.Platforms == ToolPlatform.None)
            .Select(i => i.Key)
            .ToList();

        Assert.Empty(none);
    }

    [Fact]
    public void ToolPlatform_All_IsUnionOfEveryPlatformBit()
    {
        // 加新平台位（如将来的 telegram）却忘了并进 All：新平台上的通用工具会全部消失。
        // 这条用例是加位时的绊马索。
        var union = Platforms.Aggregate(ToolPlatform.None, (acc, p) => acc | p.Bit);

        Assert.Equal(ToolPlatform.All, union);
        Assert.True(ToolPlatform.All.HasFlag(ToolPlatform.Qq));
        Assert.True(ToolPlatform.All.HasFlag(ToolPlatform.Douyin));
        Assert.True(ToolPlatform.All.HasFlag(ToolPlatform.QqBot));
    }

    [Theory]
    [InlineData(ToolPlatforms.QqBotId, ToolPlatform.QqBot)]
    [InlineData("QQBOT", ToolPlatform.QqBot)]
    [InlineData(" QqBot ", ToolPlatform.QqBot)]
    [InlineData(ToolPlatforms.QqId, ToolPlatform.Qq)]
    [InlineData(ToolPlatforms.DouyinId, ToolPlatform.Douyin)]
    [InlineData("unknown", ToolPlatform.None)]
    [InlineData("", ToolPlatform.None)]
    [InlineData(null, ToolPlatform.None)]
    public void ToolPlatforms_Parse_MapsQqBotToo(string? platform, ToolPlatform expected)
    {
        Assert.Equal(expected, ToolPlatforms.Parse(platform));
    }

    [Fact]
    public void ToolPlatforms_IsAvailable_QqAndQqBotAreDistinctPlatforms()
    {
        // 两个平台并存、不是同一个平台的别名：Qq 专有工具在 qqbot 上不给，
        // 反过来 QqBot 位也不会让 Qq 平台上的工具"顺带"可见。
        Assert.NotEqual(ToolPlatform.Qq, ToolPlatform.QqBot);
        Assert.False(ToolPlatforms.IsAvailable(ToolPlatform.QqBot, ToolPlatforms.QqId));
        Assert.False(ToolPlatforms.IsAvailable(ToolPlatform.Qq, ToolPlatforms.QqBotId));
        Assert.True(ToolPlatforms.IsAvailable(ToolPlatform.QqBot, ToolPlatforms.QqBotId));
    }

    /// <summary>
    /// 平台标识全表（<see cref="ToolPlatforms.Known"/>）必须和"标志位全集"一一对应。
    /// </summary>
    /// <remarks>
    /// 展示层（<c>ToolAdminActions.ToPlatformIds</c>）与解析层都从这里取；
    /// 漏登记一个平台的表现是"客户端分组里少了那一块"——不报错，只是悄悄缺一块。
    /// </remarks>
    [Fact]
    public void ToolPlatforms_Known_CoversEveryPlatformBit()
    {
        var union = ToolPlatforms.Known.Aggregate(ToolPlatform.None, (acc, p) => acc | p.Flag);

        Assert.Equal(ToolPlatform.All, union);
        Assert.Equal(Platforms.Length, ToolPlatforms.Known.Count);
        Assert.Equal(
            Platforms.Select(p => p.Platform).OrderBy(p => p, StringComparer.Ordinal),
            ToolPlatforms.Known.Select(p => p.Id).OrderBy(p => p, StringComparer.Ordinal));
    }

    [Fact]
    public void ToolPlatforms_IdsOf_ListsQqBotForAllPlatforms()
    {
        // wire 契约里的平台标识数组（客户端按它分组）：通用工具现在也要出现在 qqbot 组里
        Assert.Equal(
            new[] { ToolPlatforms.QqId, ToolPlatforms.DouyinId, ToolPlatforms.QqBotId },
            ToolPlatforms.IdsOf(ToolPlatform.All).ToArray());

        Assert.Equal(new[] { ToolPlatforms.QqBotId }, ToolPlatforms.IdsOf(ToolPlatform.QqBot).ToArray());
        Assert.Equal(new[] { ToolPlatforms.QqId }, ToolPlatforms.IdsOf(ToolPlatform.Qq).ToArray());
        Assert.Empty(ToolPlatforms.IdsOf(ToolPlatform.None));
    }

    /// <summary>
    /// 展示名：<c>qq</c> 与 <c>qqbot</c> 对用户都是「QQ」，只有官方平台带括号注记。
    /// </summary>
    /// <remarks>
    /// 钉住两点：① <c>qqbot</c> 不许原样漏给用户（用户不知道该念"qqbot"）；
    /// ② <c>qq</c> / <c>douyin</c> 的现有文案**一个字都不许变**（提示词和 UI 都在用）。
    /// </remarks>
    [Theory]
    [InlineData(ToolPlatforms.QqId, "QQ")]
    [InlineData("QQ", "QQ")]
    [InlineData(ToolPlatforms.DouyinId, "抖音")]
    [InlineData(ToolPlatforms.QqBotId, "QQ（官方）")]
    [InlineData("QQBOT", "QQ（官方）")]
    [InlineData(" QqBot ", "QQ（官方）")]
    [InlineData("telegram", "telegram")]   // 未登记平台原样返回
    [InlineData(null, ToolPlatforms.UnknownLabel)]
    [InlineData("", ToolPlatforms.UnknownLabel)]
    [InlineData("   ", ToolPlatforms.UnknownLabel)]
    public void ToolPlatforms_DisplayName_MapsQqBotAndKeepsExistingLabels(
        string? platform,
        string expected)
    {
        Assert.Equal(expected, ToolPlatforms.DisplayName(platform));
    }

    [Fact]
    public void PlatformLabels_ServerFacade_AgreesWithToolPlatforms()
    {
        // Server 侧门面（会话标题 / 平台总览 / 审计文案都走它）：不得另有一套文案
        Assert.Equal("QQ", ZipperAIQQ.Server.Contacts.PlatformLabels.Label("qq"));
        Assert.Equal("抖音", ZipperAIQQ.Server.Contacts.PlatformLabels.Label("douyin"));
        Assert.Equal("QQ（官方）", ZipperAIQQ.Server.Contacts.PlatformLabels.Label("qqbot"));
        Assert.Equal("未知平台", ZipperAIQQ.Server.Contacts.PlatformLabels.Label(null));
    }
}
