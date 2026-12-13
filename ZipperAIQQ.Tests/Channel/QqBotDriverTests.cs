using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Server.Configuration;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// <c>qq.driver</c> 开关 + 必需项校验的口径（B6 之后：official 是唯一可用值）。
/// </summary>
/// <remarks>
/// <para>
/// B6（2026-12-12）NapCat 归档下线之后这个开关只有一个作用：**让还写着 <c>napcat</c> 的部署
/// 明确失败并看到归档点**，而不是被静默换一条完全不同的链路。
/// </para>
/// <para>
/// 所以这里钉三件事：① 默认是 <c>official</c>；② 拼错回落 <c>official</c>（一个拼写错误
/// 不该让服务起不来）；③ 显式写 <c>napcat</c> 时 <see cref="ServerOptions.ValidateRequired"/>
/// 抛出且文案里带归档点 + 文档路径。
/// </para>
/// </remarks>
public sealed class QqBotDriverTests
{
    [Theory]
    [InlineData("official", QqDriver.Official)]
    [InlineData("OFFICIAL", QqDriver.Official)]
    [InlineData("napcat", QqDriver.NapCat)]      // 认得，但要留给启动校验去拒
    [InlineData("  Napcat  ", QqDriver.NapCat)]
    [InlineData(null, QqDriver.Official)]        // 空 → 默认
    [InlineData("", QqDriver.Official)]
    [InlineData("offical", QqDriver.Official)]   // 拼错 → 默认
    [InlineData("onebot", QqDriver.Official)]    // 旧名也算认不出 → 默认
    public void 驱动值规范化且认不出的回落official(string? driver, string expected)
        => Assert.Equal(expected, QqDriver.Normalize(driver));

    [Fact]
    public void 只认两个驱动值且能认出已归档的那个()
    {
        Assert.True(QqDriver.IsKnown("official"));
        Assert.True(QqDriver.IsKnown("NapCat"));
        Assert.False(QqDriver.IsKnown("onebot"));
        Assert.False(QqDriver.IsKnown(""));

        Assert.True(QqDriver.IsOfficial("Official"));
        Assert.False(QqDriver.IsOfficial("napcat"));

        // IsRetired 是"该拒绝启动"的判据，与 IsKnown 不是一回事
        Assert.True(QqDriver.IsRetired("napcat"));
        Assert.True(QqDriver.IsRetired(" NAPCAT "));
        Assert.False(QqDriver.IsRetired("official"));
        Assert.False(QqDriver.IsRetired(null));
    }

    [Fact]
    public void 默认走official且NapCat地址不再是必需项()
    {
        var options = CreateBase();

        Assert.Equal(QqDriver.Official, options.QqDriver);
        Assert.True(options.UseOfficialQq);

        // NapCat 的 wsUrl 空着也不该拦 —— 那条判断随 NapCat 一起删了
        // （旧部署的 server.yaml 里还有 napcat.wsUrl，读到它只是不再消费）。
        // 这里缺的是 qqbot 凭据，所以报的是凭据，不是 ZIPPER_NAPCAT_WS。
        var ex = Assert.Throws<InvalidOperationException>(() => options.ValidateRequired());
        Assert.DoesNotContain("ZIPPER_NAPCAT_WS", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ZIPPER_QQBOT_APPID", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 配成已归档的napcat时启动即失败且指向归档点()
    {
        var options = CreateBase() with
        {
            QqDriver = QqDriver.NapCat,
            // 凭据配齐也不行：失败原因是"驱动已归档"，不是缺配置
            QqBot = new QqBotOptions { AppId = "app", AppSecret = "secret" },
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.ValidateRequired());

        // 三件事必须在文案里：① 已归档 ② 归档点在哪 ③ 想回切看哪份文档
        Assert.Contains("已不可用", ex.Message, StringComparison.Ordinal);
        Assert.Contains("归档", ex.Message, StringComparison.Ordinal);
        Assert.Contains("archive/napcat-onebot-2026-12", ex.Message, StringComparison.Ordinal);
        Assert.Contains("archive/napcat", ex.Message, StringComparison.Ordinal);
        Assert.Contains("NapCat-OneBot通道归档.md", ex.Message, StringComparison.Ordinal);
        Assert.Contains("official", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 凭据配齐时校验通过()
    {
        var options = CreateBase() with
        {
            QqBot = new QqBotOptions { AppId = "app", AppSecret = "secret" },
        };

        options.ValidateRequired();
    }

    [Fact]
    public void 官方通道缺凭据时拒绝启动并说明缺哪项()
    {
        var options = CreateBase() with
        {
            QqBot = new QqBotOptions { AppId = "app" }, // 少 secret
        };

        var ex = Assert.Throws<InvalidOperationException>(() => options.ValidateRequired());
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
        // legacy 字段仍必填（旧 yaml 里还有），但不再参与校验
        NapCatWebSocketUrl = string.Empty,
        LlmApiKey = "k",
        LlmBaseUrl = "https://example.invalid",
        LlmModel = "m",
    };
}
