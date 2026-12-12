using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Server.Configuration;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// <c>qq.driver</c> 开关（A-6 回切路径）+ 必需项校验的口径。
/// </summary>
/// <remarks>
/// 这个开关只有一个作用：**回滚**。所以它的默认值必须稳（napcat），
/// 拼错时也不能把服务卡在启动阶段。
/// </remarks>
public sealed class QqBotDriverTests
{
    [Theory]
    [InlineData("official", "official")]
    [InlineData("OFFICIAL", "official")]
    [InlineData("napcat", "napcat")]
    [InlineData("  Napcat  ", "napcat")]
    [InlineData(null, "napcat")]
    [InlineData("offical", "napcat")]
    public void 驱动值规范化且拼错回落napcat(string? driver, string expected)
        => Assert.Equal(expected, QqDriver.Normalize(driver));

    [Fact]
    public void 只认两个驱动值()
    {
        Assert.True(QqDriver.IsKnown("official"));
        Assert.True(QqDriver.IsKnown("NapCat"));
        Assert.False(QqDriver.IsKnown("onebot"));
        Assert.False(QqDriver.IsKnown(""));
        Assert.False(QqDriver.IsOfficial("napcat"));
        Assert.True(QqDriver.IsOfficial("Official"));
    }

    [Fact]
    public void 默认走napcat且必需项里要NapCat地址()
    {
        var options = CreateBase();

        Assert.Equal(QqDriver.NapCat, options.QqDriver);
        Assert.False(options.UseOfficialQq);

        var ex = Assert.Throws<InvalidOperationException>(options.ValidateRequired);
        Assert.Contains("ZIPPER_NAPCAT_WS", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 切到官方通道后NapCat地址不再必需()
    {
        var options = CreateBase() with
        {
            QqDriver = QqDriver.Official,
            QqBot = new QqBotOptions { AppId = "app", AppSecret = "secret" },
        };

        // NapCat 地址是空的，但走官方通道 → 不该再拦
        Assert.True(options.UseOfficialQq);
        options.ValidateRequired();
    }

    [Fact]
    public void 官方通道缺凭据时拒绝启动并说明缺哪项()
    {
        var options = CreateBase() with
        {
            QqDriver = QqDriver.Official,
            QqBot = new QqBotOptions { AppId = "app" }, // 少 secret
        };

        var ex = Assert.Throws<InvalidOperationException>(options.ValidateRequired);
        Assert.Contains("ZIPPER_QQBOT_APPID", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ZIPPER_QQBOT_SECRET", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 官方通道的默认地址与intents是实测值()
    {
        var options = new QqBotOptions();

        Assert.Equal("https://api.bot.qq.com", options.ApiBase);
        Assert.Equal(33_554_432, options.Intents);
        Assert.Equal(1 << 25, QqBotOptions.DefaultIntents);
        Assert.Equal(string.Empty, options.WebSocketUrl); // 空 = 自动取 /gateway/bot
        Assert.Equal(60, options.TokenRefreshLeadSeconds);
        Assert.False(options.IsConfigured);
    }

    private static ServerOptions CreateBase() => new()
    {
        NapCatWebSocketUrl = string.Empty,
        LlmApiKey = "k",
        LlmBaseUrl = "https://example.invalid",
        LlmModel = "m",
    };
}
