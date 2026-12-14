using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// P1-7 / A-8：工具可见性要按**通道能力**过滤，而不只是按平台归属过滤。
/// </summary>
/// <remarks>
/// <para>
/// 表情表已下线（2026-12-13 改成图库），**今天没有任何工具要求能力位** —— 图库发的是本地图片文件，
/// 任何通道都能发。这个接缝仍然要守住：能力位是"这条通道真的做不做得到"的唯一表达方式，
/// 判定逻辑也留着，只是现在没有工具用它。
/// </para>
/// </remarks>
public sealed class ToolCapabilityFilterTests
{
    /// <summary>当前枚举声明的全部能力位（用来验证能力齐全时仍受平台归属过滤）。</summary>
    private const ChannelCapabilities AllCapabilities =
        ChannelCapabilities.Standard | ChannelCapabilities.Markdown;

    /// <summary>
    /// 官方通道的声明（<c>QqBotChannel.Capabilities</c>）：Text|Image|Markdown|Reply|Mention。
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
        // 表情表下线后，表里不该还有任何工具要求能力位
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
        Assert.False(ToolCatalog.IsAvailableOn(DouyinTools.FriendsToolName, ToolPlatforms.QqBotId, AllCapabilities));
        Assert.False(ToolCatalog.IsAvailableOn(DouyinTools.FriendsToolName, ToolPlatforms.QqId, AllCapabilities));

        // 平台位放行 + 无能力要求 → 可见
        Assert.True(ToolCatalog.IsAvailableOn(DouyinTools.FriendsToolName, ToolPlatforms.DouyinId, AllCapabilities));
    }
}
