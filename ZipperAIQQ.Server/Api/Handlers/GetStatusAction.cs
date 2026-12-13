using System.Text.Json;
using ZipperAIQQ.Agent.Llm;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Storage.Messages;
using ZipperAIQQ.Storage.Schedules;

namespace ZipperAIQQ.Server.Api.Handlers;

/// <summary>服务端状态：运行时长、通道连接、模型、会话数、待执行任务数。</summary>
public sealed class GetStatusAction : IApiAction
{
    /// <summary>「当前生效通道」的平台码（复合通道的主平台，B6 之后是 <c>qqbot</c>）。</summary>
    private readonly string _activePlatform;
    private readonly IMessageStore _messages;
    private readonly IScheduleStore _schedules;
    private readonly ServerOptions _options;
    private readonly IChatClientProvider _clients;
    private readonly ChannelHealthRegistry _health;
    private readonly IReadOnlyList<IRecoverableChannel> _channels;

    public GetStatusAction(
        IMessageChannel channel,
        IMessageStore messages,
        IScheduleStore schedules,
        ServerOptions options,
        IChatClientProvider clients,
        ChannelHealthRegistry health,
        IEnumerable<IRecoverableChannel> channels)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(schedules);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(channels);

        _activePlatform = channel.Platform;
        _messages = messages;
        _schedules = schedules;
        _options = options;
        _clients = clients;
        _health = health;
        _channels = channels.ToList();
    }

    public string Name => "getStatus";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var sessions = await _messages.ListSessionsAsync(500, ct).ConfigureAwait(false);
        var pending = await _schedules.CountPendingAsync(ct).ConfigureAwait(false);

        return new
        {
            // 进程运行时长，不是系统运行时长 —— Environment.TickCount64 是**系统**开机时间，
            // 之前用它导致「刚重启的服务显示已运行 25 小时」（实测踩到）。
            uptimeSeconds = (long)(DateTimeOffset.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalSeconds,

            // B7 ①：以前读的是容器里那个 `IClientTransport` 单例 —— B6 之后没有任何通道拥有它，
            // IsConnected 恒为 false（"连着也显示未连接"）。现在改读**当前生效通道**的实时值：
            // 口径与 channels[] 里的 connected 同源（IRecoverableChannel.IsConnected），
            // 平台取主平台（复合通道的第一条），所以换主平台不用改这里。
            // 字段名保持不变：客户端/外部脚本按它取值，改名等于破坏既有契约。
            channelConnected = ChannelConnectivity.IsConnected(_activePlatform, _channels),
            model = _clients.CurrentModel ?? _options.LlmModel,
            sessions = sessions.Count,
            pendingTasks = pending,
            httpAddress = _options.HttpAddress,

            // C-5：每个通道的健康快照（客户端/告警都读这一份，避免各自拼口径）
            channels = _channels.Select(channel =>
            {
                var monitor = _health.Get(channel.Platform);
                return new
                {
                    platform = channel.Platform,
                    connected = channel.IsConnected,
                    state = monitor.IsChannelDown ? "open" : "closed",
                    consecutiveFailures = monitor.ConsecutiveFailures,
                    disconnectCount = monitor.DisconnectCount,
                    lastDowntimeSeconds = monitor.LastDowntime?.TotalSeconds,
                };
            }).ToList(),
        };
    }
}
