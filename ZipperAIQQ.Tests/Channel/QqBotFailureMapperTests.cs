using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.QqBot;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 官方错误码 → <see cref="FailureKind"/>。
/// </summary>
/// <remarks>
/// 这张表决定"要不要再叫一次模型"：把「主动消息未授权」判成瞬时故障就会无限重试。
/// 码值全部来自实测清单（B0 §二），不是按文档猜的。
/// </remarks>
public sealed class QqBotFailureMapperTests
{
    private const string Platform = QqBotChannel.PlatformName;

    [Theory]
    [InlineData(QqBotFailureMapper.ProactiveRateLimited, FailureKind.RateLimited)]
    [InlineData(QqBotFailureMapper.ProactiveNotAllowed, FailureKind.ChannelSendFailed)]
    [InlineData(QqBotFailureMapper.MediaTransferFailed, FailureKind.ChannelSendFailed)]
    [InlineData(QqBotFailureMapper.MessageIdExpired, FailureKind.ChannelSendFailed)]
    [InlineData(QqBotFailureMapper.BotMuted, FailureKind.ChannelSendFailed)]
    [InlineData(QqBotFailureMapper.DuplicateMessage, FailureKind.ChannelSendFailed)]
    [InlineData(QqBotFailureMapper.ContentTooLong, FailureKind.ContentInvalid)]
    [InlineData(QqBotFailureMapper.ContentRejected, FailureKind.ContentInvalid)]
    [InlineData(40054010, FailureKind.ContentInvalid)]
    [InlineData(300001, FailureKind.ChannelSendFailed)]
    [InlineData(999999, FailureKind.ChannelSendFailed)]
    public void 平台错误码映射到失败分类(int code, FailureKind expected)
        => Assert.Equal(expected, QqBotFailureMapper.Classify(code, null));

    [Theory]
    [InlineData(429, FailureKind.RateLimited)]
    [InlineData(401, FailureKind.ChannelUnavailable)]
    [InlineData(403, FailureKind.ChannelUnavailable)]
    [InlineData(500, FailureKind.ChannelSendFailed)]
    [InlineData(503, FailureKind.ChannelSendFailed)]
    [InlineData(404, FailureKind.TargetInvalid)]
    public void HTTP状态兜底映射(int status, FailureKind expected)
        => Assert.Equal(expected, QqBotFailureMapper.Classify(null, status));

    [Fact]
    public void 平台错误码优先于HTTP状态()
    {
        // 400 但 body 说是主动消息超频控 → 按频控处理（可退避，别当内容问题）
        Assert.Equal(
            FailureKind.RateLimited,
            QqBotFailureMapper.Classify(QqBotFailureMapper.ProactiveRateLimited, 400));
    }

    [Fact]
    public void 零错误码视为没有错误码()
    {
        Assert.Equal(FailureKind.Unknown, QqBotFailureMapper.Classify(0, null));
        Assert.Equal(FailureKind.RateLimited, QqBotFailureMapper.Classify(0, 429));
    }

    [Fact]
    public void 可读原因带码值与中文说明()
    {
        var reason = QqBotFailureMapper.Describe(
            QqBotFailureMapper.ProactiveNotAllowed, 400, "no permission");

        Assert.Contains("40034105", reason, StringComparison.Ordinal);
        Assert.Contains("主动消息未授权", reason, StringComparison.Ordinal);
        Assert.Contains("no permission", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void 语义异常类型与分类一致()
    {
        Assert.IsType<ChannelUnavailableException>(
            QqBotFailureMapper.ToException(Platform, null, 401, null));

        Assert.IsType<ContentInvalidException>(
            QqBotFailureMapper.ToException(Platform, QqBotFailureMapper.ContentTooLong, 400, null));

        // RateLimited 没有专属异常类型 → 折成"这一条没发出去"，原因里保留频控说明
        var rateLimited = QqBotFailureMapper.ToException(
            Platform, QqBotFailureMapper.ProactiveRateLimited, 400, null);
        var sendFailed = Assert.IsType<ChannelSendFailedException>(rateLimited);
        Assert.Contains("40034100", sendFailed.Message, StringComparison.Ordinal);
        Assert.Equal(Platform, sendFailed.Platform);
    }
}
