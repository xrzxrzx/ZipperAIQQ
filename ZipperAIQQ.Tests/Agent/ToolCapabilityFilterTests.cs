using ZipperAIQQ.Agent.Faces;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// P1-7 / A-8：工具可见性要按**通道能力**过滤，而不只是按平台归属过滤。
/// </summary>
/// <remarks>
/// <c>list_faces</c> 是这条的判据：它走统一抽象、平台位怎么标都不对，
/// 真正决定"能不能用"的是通道有没有表情表（<see cref="ChannelCapabilities.Face"/>）。
/// 官方 <c>qqbot</c> 没有 → 不可见；NapCat（<c>qq</c>）有 → 可见。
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
    public void List_faces_requires_the_face_capability()
    {
        Assert.Equal(ChannelCapabilities.Face, ToolCatalog.RequiredCapabilitiesOf(ListFacesTool.ToolName));
    }

    [Fact]
    public void List_faces_is_visible_when_the_channel_can_send_faces()
    {
        Assert.True(ToolCatalog.IsAvailableOn(ListFacesTool.ToolName, ToolPlatforms.QqId, NapCat));
    }

    [Fact]
    public void List_faces_is_hidden_on_qqbot_which_has_no_face_catalog()
    {
        // A-8 的原始缺陷：平台位是 All、又没有任何能力要求 → 官方会话里照样可见
        Assert.False(ToolCatalog.IsAvailableOn(ListFacesTool.ToolName, ToolPlatforms.QqBotId, QqBot));

        // 平台位本身仍然放行（All）—— 拦住它的是能力，不是平台
        Assert.True(ToolCatalog.IsAvailableOn(ListFacesTool.ToolName, ToolPlatforms.QqBotId));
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
        // Face 是新加的一位：不能和既有位撞（撞了就等于给所有标准通道开了表情）
        Assert.Equal(0, (int)(ChannelCapabilities.Face & ChannelCapabilities.Standard));
        Assert.Equal(1 << 5, (int)ChannelCapabilities.Face);
    }
}
