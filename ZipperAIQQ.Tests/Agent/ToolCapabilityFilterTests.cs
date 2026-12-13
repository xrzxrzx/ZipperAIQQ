using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// P1-7 / A-8：工具可见性要按**通道能力**过滤，而不只是按平台归属过滤。
/// </summary>
/// <remarks>
/// <para>
/// 当年的判据是 <c>list_faces</c>：它走统一抽象、平台位怎么标都不对，
/// 真正决定"能不能用"的是通道有没有表情表（<see cref="ChannelCapabilities.Face"/>）。
/// </para>
/// <para>
/// 表情表已下线（2026-12-13 改成图库），**今天没有任何工具要求能力位** —— 图库发的是本地图片文件，
/// 任何通道都能发。这个接缝仍然要守住：能力位是"这条通道真的做不做得到"的唯一表达方式，
/// 所以位本身留着，判定逻辑也留着，只是现在没有工具用它。
/// </para>
/// </remarks>
public sealed class ToolCapabilityFilterTests
{
    /// <summary>NapCat 当时的声明（<c>NapCatChannel.Capabilities</c>，通道已归档；这里只当一个"能力很全"的样例）。</summary>
    private const ChannelCapabilities NapCat = ChannelCapabilities.Standard | ChannelCapabilities.Face;

    /// <summary>
    /// 官方通道的声明（<c>QqBotChannel.Capabilities</c>）：Text|Image|Markdown|Reply|Mention —— **没有 Face**。
    /// </summary>
    private const ChannelCapabilities QqBot =
        ChannelCapabilities.Text
        | ChannelCapabilities.Image
        | ChannelCapabilities.Markdown
        | ChannelCapabilities.Reply
        | ChannelCapabilities.Mention;

    [Fact]
    public void Gallery_tools_require_no_capability_bits()
    {
        // 图库不走平台专属 API：能力再少的通道也能发本地图片
        Assert.Equal(ChannelCapabilities.None, ToolCatalog.RequiredCapabilitiesOf(GalleryTools.ListToolName));
        Assert.Equal(ChannelCapabilities.None, ToolCatalog.RequiredCapabilitiesOf(GalleryTools.SaveToolName));

        Assert.True(ToolCatalog.IsAvailableOn(GalleryTools.ListToolName, ToolPlatforms.QqBotId, QqBot));
        Assert.True(ToolCatalog.IsAvailableOn(GalleryTools.SaveToolName, ToolPlatforms.QqBotId, QqBot));
        Assert.True(ToolCatalog.IsAvailableOn(GalleryTools.ListToolName, ToolPlatforms.QqBotId, ChannelCapabilities.None));
    }

    [Fact]
    public void No_tool_requires_a_capability_bit_today()
    {
        // 表情表下线后，表里不该还有任何工具要 Face 位 —— 有的话它会永远不可见（没有通道带这一位）
        var demanding = ToolCatalog.All
            .Where(i => ToolCatalog.RequiredCapabilitiesOf(i.Key) != ChannelCapabilities.None)
            .Select(i => i.Key)
            .ToList();

        Assert.Empty(demanding);
    }

    [Fact]
    public void Tools_without_capability_requirements_are_unaffected()
    {
        Assert.Equal(ChannelCapabilities.None, ToolCatalog.RequiredCapabilitiesOf(SendMessageTool.ToolName));

        // 没有要求 → 能力再少也可见（否则"关掉某一项能力"会把通用工具一起带走）
        Assert.True(ToolCatalog.IsAvailableOn(SendMessageTool.ToolName, ToolPlatforms.QqBotId, QqBot));
        Assert.True(ToolCatalog.IsAvailableOn(SendMessageTool.ToolName, ToolPlatforms.QqBotId, ChannelCapabilities.None));

        // 未登记的工具同样视为"无要求"
        Assert.Equal(ChannelCapabilities.None, ToolCatalog.RequiredCapabilitiesOf("brand_new_tool"));
        Assert.True(ToolCatalog.IsAvailableOn("brand_new_tool", ToolPlatforms.QqBotId, ChannelCapabilities.None));
    }

    [Fact]
    public void Platform_filter_still_wins_over_capabilities()
    {
        // 两层判定是"与"：平台位不放行时，能力再全也不可见
        Assert.False(ToolCatalog.IsAvailableOn(DouyinTools.FriendsToolName, ToolPlatforms.QqBotId, NapCat));
        Assert.False(ToolCatalog.IsAvailableOn(DouyinTools.FriendsToolName, ToolPlatforms.QqId, NapCat));

        // 平台位放行 + 无能力要求 → 可见
        Assert.True(ToolCatalog.IsAvailableOn(DouyinTools.FriendsToolName, ToolPlatforms.DouyinId, NapCat));
    }

    [Fact]
    public void Capability_bits_are_distinct()
    {
        // Face 这一位保留（平台能力描述，不随工具下线），且不能和既有位撞
        Assert.Equal(0, (int)(ChannelCapabilities.Face & ChannelCapabilities.Standard));
        Assert.Equal(1 << 5, (int)ChannelCapabilities.Face);
    }
}
