using ZipperAIQQ.Channel.Reliability;

namespace ZipperAIQQ.Server.Api;

/// <summary>
/// 「当前生效通道」的连通性口径（B7 ①）：<c>getStatus.channelConnected</c> 与 WS <c>qq.state</c> 共用这一份。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>：B6（NapCat 下线）之后，容器里那个 <c>IClientTransport</c> 单例
/// **没有任何通道拥有它**了（官方通道用自己的 transport，见
/// <c>ServiceRegistration.Channels.cs</c>）。继续读它，<c>IsConnected</c> 恒为 <c>false</c> ——
/// 表现就是"通道明明连着，状态页却写未连接"。所以这两个消费点改为按**平台**到
/// <see cref="IRecoverableChannel"/> 里取实时值。
/// </para>
/// <para>
/// <b>为什么权威来源是 <see cref="IRecoverableChannel.IsConnected"/>，不是
/// <see cref="Channels.ChannelHealthRegistry"/></b>：健康监视器记的是「发送失败次数 / 是否熔断」，
/// 是**派生态**（发送成功它才回落，与"连接断了没"不是一回事）；连接本身的事实只有通道自己知道。
/// 两者都出现在 <c>getStatus.channels[]</c> 里，各说各的（<c>connected</c> / <c>state</c>），
/// 不要拿其中一个去推另一个。
/// </para>
/// <para>
/// <b>「当前生效通道」怎么定</b>：取复合通道的 <c>IMessageChannel.Platform</c>（= 注册顺序里的
/// 主平台，见 <c>CompositeMessageChannel</c> 的类型注释）。B6 之后它就是 <c>qqbot</c>；
/// 不在 <c>Api</c> 层写死平台字面量，将来换主平台不用改这里。
/// </para>
/// </remarks>
public static class ChannelConnectivity
{
    /// <summary>
    /// 取指定平台的**实时**连通性；该平台没有注册通道（= 没接入，不是断线）时给 <c>false</c>。
    /// </summary>
    /// <remarks>
    /// 平台码大小写不敏感（<c>qqbot</c> / <c>QqBot</c> 都算同一个）：
    /// 与 <c>AccessKeys.Normalize</c> 的口径一致，免得同一个平台在此处被当成两个。
    /// </remarks>
    public static bool IsConnected(string platform, IEnumerable<IRecoverableChannel> channels)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);
        ArgumentNullException.ThrowIfNull(channels);

        foreach (var channel in channels)
        {
            if (string.Equals(channel.Platform, platform, StringComparison.OrdinalIgnoreCase))
            {
                return channel.IsConnected;
            }
        }

        return false;
    }
}
