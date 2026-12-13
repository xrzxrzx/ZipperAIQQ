using ZipperAIQQ.Agent.Tools;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>会话 ID 解析（问题记录 03 #3）。</summary>
public sealed class SessionRefParserTests
{
    [Theory]
    [InlineData("qq:p10001", ChatType.Private, "10001")]
    [InlineData("qq:g123456", ChatType.Group, "123456")]
    [InlineData("QQ:P1", ChatType.Private, "1")]
    public void ParsesValidRefs(string raw, ChatType type, string id)
    {
        Assert.True(SessionRefParser.TryParse(raw, "qq", out var chat, out var error));
        Assert.Null(error);
        Assert.Equal("qq", chat.Platform);
        Assert.Equal(type, chat.Type);
        Assert.Equal(id, chat.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("10001")]
    [InlineData("qq:")]
    [InlineData("qq:x123")]
    [InlineData("qq:p")]
    [InlineData("qq:p12a")]
    [InlineData("tg:p1")]
    public void RejectsInvalidRefs(string raw)
    {
        Assert.False(SessionRefParser.TryParse(raw, "qq", out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    /// <summary>
    /// 官方平台（<c>qqbot</c>）：openid 是 **32 位十六进制串**，含 A–F、比 QQ 号长得多 ——
    /// 旧版"号码必须纯数字"的口径会把它整条拒掉（迁移方案 §4 B2 / 验收 A-10）。
    /// </summary>
    [Theory]
    [InlineData(
        "qqbot:p3F739E1F2C733620681C1483CFBC9B04",
        ChatType.Private,
        "3F739E1F2C733620681C1483CFBC9B04")]
    [InlineData(
        "qqbot:g0123456789ABCDEF0123456789ABCDEF",
        ChatType.Group,
        "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData(
        "QQBOT:P3F739E1F2C733620681C1483CFBC9B04",
        ChatType.Private,
        "3F739E1F2C733620681C1483CFBC9B04")]
    public void ParsesQqBotRefs(string raw, ChatType type, string id)
    {
        Assert.True(SessionRefParser.TryParse(raw, "qqbot", out var chat, out var error));
        Assert.Null(error);
        Assert.Equal("qqbot", chat.Platform);
        Assert.Equal(type, chat.Type);
        Assert.Equal(id, chat.Id);   // openid **不做大小写归一**：它就是一段不透明串
    }

    [Fact]
    public void QqBotRef_RoundTripsThroughSessionId()
    {
        const string raw = "qqbot:g0123456789ABCDEF0123456789ABCDEF";

        Assert.True(SessionRefParser.TryParse(raw, "qqbot", out var first, out var error1));
        Assert.Null(error1);

        // 生成（ChatRef.SessionId）→ 再解析：必须回到同一个 ChatRef，且字符串逐字一致
        Assert.Equal(raw, first.SessionId);

        Assert.True(SessionRefParser.TryParse(first.SessionId, "qqbot", out var second, out var error2));
        Assert.Null(error2);
        Assert.Equal(first, second);
    }

    /// <summary>
    /// 抖音 uid 也不是纯数字（旧版因此在别处被绕开，见 <c>FeedbackActions</c> 的注释）。
    /// 白名单平台一律放宽到字母 / 数字 / 下划线 / 连字符。
    /// </summary>
    [Theory]
    [InlineData("douyin:pMS4wLjABAAAA_abc-123")]
    [InlineData("qqbot:p3F739E1F2C733620681C1483CFBC9B04")]
    public void PlatformIdsAreNotDigitsOnlyButQqStaysDigitsOnly(string raw)
    {
        var platform = raw[..raw.IndexOf(':')];
        Assert.True(SessionRefParser.TryParse(raw, platform, out var chat, out var error));
        Assert.Null(error);
        Assert.Equal(platform, chat.Platform);

        // QQ 号仍是纯数字：写错的 QQ 号不许悄悄变成另一个会话
        Assert.False(SessionRefParser.TryParse("qq:p12a", "qq", out _, out _));
    }

    /// <summary>
    /// 平台前缀是白名单：<c>qq</c> / <c>qqbot</c> / <c>douyin</c>，别的一律报错，
    /// 且报错文案要**列出可用前缀**（否则使用者只能靠猜）。
    /// </summary>
    [Fact]
    public void WhitelistPlatformsAreAccepted_AndErrorListsThem()
    {
        Assert.True(SessionRefParser.TryParse("qq:p10001", "qqbot", out var qq, out _));
        Assert.Equal("qq", qq.Platform);

        Assert.True(SessionRefParser.TryParse("qqbot:p3F739E1F2C733620681C1483CFBC9B04", "qq", out var bot, out _));
        Assert.Equal("qqbot", bot.Platform);

        Assert.True(SessionRefParser.TryParse("douyin:gGroup_1", "qq", out var douyin, out _));
        Assert.Equal("douyin", douyin.Platform);

        Assert.False(SessionRefParser.TryParse("telegram:p1", "qq", out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("qqbot", error);
        Assert.Contains("douyin", error);
    }

    /// <summary>
    /// 旧口径的保留：非白名单平台仍接受"当前通道自己"（例如邮件的 <c>mail</c>，
    /// 那个平台标识不在三家里，但它是真实存在的通道）。
    /// </summary>
    [Fact]
    public void DefaultPlatformOutsideWhitelist_IsStillAccepted()
    {
        Assert.True(SessionRefParser.TryParse("mail:p123", "mail", out var chat, out var error));
        Assert.Null(error);
        Assert.Equal("mail", chat.Platform);
    }
}
