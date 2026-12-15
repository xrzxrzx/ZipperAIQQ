using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// QQ 官方机器人通道（群 + 单聊，v2 API + 官方网关）。
/// </summary>
/// <remarks>
/// <para>
/// 平台标识 <see cref="PlatformName"/> = <c>qqbot</c>，与 NapCat 的 <c>qq</c> **并存不冲突**：
/// 两者是两套平台语义（openid vs QQ 号），会话 ID、名单、主人全都不通用。
/// </para>
/// <para>
/// 能力声明：<c>Text | Image | Markdown | Reply | Mention</c>，但
/// <b><see cref="ChannelCapabilities.Mention"/> 以 <see cref="ChannelCapabilities.Markdown"/> 为前提</b>
/// —— 实测 @ 单个成员只在 <c>msg_type=2</c>（markdown）里生效。
/// </para>
/// <para>
/// 官方平台**没有**的能力（好友列表 / 群列表 / 群成员 / 戳一戳 / 改签名 / 通用 API）一律
/// <see cref="NotSupportedException"/> + 中文原因，**绝不返回假成功**。
/// </para>
/// </remarks>
public sealed partial class QqBotChannel : IMessageChannel, IContactDirectory, IRecoverableChannel, IPlatformRequestedReconnect, IAsyncDisposable
{
    /// <summary>平台标识（与 <see cref="ChatRef.Platform"/> 对应）。</summary>
    public const string PlatformName = "qqbot";

    /// <summary>
    /// 被动回复窗口（保守取 5 分钟）。
    /// </summary>
    /// <remarks>
    /// 官方文档同一页写了 5 分钟与 60 分钟两种，实测没测（U-3）。保守侧取 5 分钟：
    /// 超出就退化成主动消息，而不是发出去等一个 <c>40034005</c>。
    /// </remarks>
    private static readonly TimeSpan PassiveWindowLifetime = TimeSpan.FromMinutes(5);

    /// <summary>去重容量（消息 id LRU）。</summary>
    private const int DedupeCapacity = 512;

    private readonly QqBotOptions _options;
    private readonly IClientTransport _transport;
    private readonly IQqBotApiClient _api;
    private readonly QqBotMediaUploader _uploader;
    private readonly QqBotGatewaySession _gateway;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    private readonly System.Threading.Channels.Channel<InboundEvent> _queue =
        System.Threading.Channels.Channel.CreateUnbounded<InboundEvent>(
            new System.Threading.Channels.UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });

    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly object _dedupeGate = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();

    private readonly object _passiveGate = new();
    private readonly Dictionary<string, PassiveWindow> _passive = new(StringComparer.Ordinal);

    /// <summary>
    /// 机器人在各群的 <c>member_openid</c>（来自 <c>bot_state</c>）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 这两个用途都**不涉及入站 @ 判定**（P0-1，见 <see cref="OnDispatch"/>）：
    /// <list type="number">
    ///   <item>自激过滤：判断入站消息的 <c>author.member_openid</c> 是不是机器人自己；</item>
    ///   <item>出站 @：<c>&lt;qqbot-at-user id="…"/&gt;</c> 的 <c>id</c> 填的是 **member_openid**（群内身份）。</item>
    /// </list>
    /// 入站 <see cref="MentionSegment"/> 里放的必须是 <see cref="SelfId"/>（READY 的 <c>user.id</c>）——
    /// 两者**不是同一个值**，混用会让该群的 @ 静默失效。
    /// </remarks>
    private readonly ConcurrentDictionary<string, string> _selfMemberOpenIds = new(StringComparer.Ordinal);

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private string? _selfId;

    private int _disposed;

    public QqBotChannel(
        QqBotOptions options,
        IClientTransport transport,
        IQqBotTokenSource auth,
        IQqBotApiClient api,
        QqBotMediaUploader uploader,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(uploader);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _transport = transport;
        _api = api;
        _uploader = uploader;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;

        _gateway = new QqBotGatewaySession(transport, auth, options, logger, PlatformName);
        _gateway.Ready += OnReady;
        _gateway.Dispatch += OnDispatch;
    }

    /// <inheritdoc />
    public string Platform => PlatformName;

    /// <summary>
    /// 机器人**全局账号**（READY 的 <c>user.id</c>）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 与 <c>bot_state.member_openid</c>（群内身份）**不是同一个值**，别混用。三个 id 的分工：
    /// <list type="table">
    ///   <item><term><c>user.id</c>（= 本属性）</term><description>编排层的 <c>selfId</c>；
    ///        入站 @ 判定（<see cref="MentionSegment"/>.UserId）**只能**是它</description></item>
    ///   <item><term><c>member_openid</c></term><description>机器人在**某个群**里的身份；
    ///        只用于<b>出站 @</b>（<c>&lt;qqbot-at-user id="…"/&gt;</c>）与自激过滤</description></item>
    ///   <item><term><c>group_openid</c> / <c>user_openid</c></term><description>会话 ID（发送目标）</description></item>
    /// </list>
    /// </remarks>
    public string? SelfId => _selfId;

    /// <inheritdoc />
    public event Action<string>? SelfIdChanged;

    /// <summary>
    /// 能力：文本 / 图片 / markdown / 引用 / @。
    /// </summary>
    /// <remarks><c>Mention</c> 依赖 <c>Markdown</c>（纯文本里 @ 标签不解析，实测）。</remarks>
    public ChannelCapabilities Capabilities =>
        ChannelCapabilities.Text
        | ChannelCapabilities.Image
        | ChannelCapabilities.Markdown
        | ChannelCapabilities.Reply
        | ChannelCapabilities.Mention;

    /// <inheritdoc />
    public bool IsConnected => _gateway.IsConnected;

    /// <summary>
    /// 启动网关连接循环（**不阻塞**：连不上由循环自己退避重试）。
    /// </summary>
    /// <remarks>幂等：已在跑就直接返回。</remarks>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loopTask is { IsCompleted: false })
            {
                return;
            }

            if (!_options.IsConfigured)
            {
                throw new InvalidOperationException(
                    "QQ 官方通道缺少 appId / appSecret（ZIPPER_QQBOT_APPID / ZIPPER_QQBOT_SECRET），无法启动。");
            }

            _loopCts?.Dispose();
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;

            _loopTask = Task.Run(() => GatewayLoopAsync(token), CancellationToken.None);
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var evt in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return evt;
        }
    }

    // ─────────────────────────── IRecoverableChannel ───────────────────────────

    /// <summary>
    /// 恢复一次：循环还在跑就只报告状态；已停下则重新拉起。
    /// </summary>
    /// <remarks>退避等待不在这里做（<see cref="ReconnectPolicy"/> 的事，Supervisor 统一调）。</remarks>
    public async Task<bool> TryRecoverAsync(CancellationToken ct)
    {
        if (IsConnected)
        {
            return true;
        }

        if (_loopTask is { IsCompleted: false })
        {
            // 连接循环自己正在重试 —— 再叫一次 StartAsync 只会多一条连接
            return false;
        }

        await StartAsync(ct).ConfigureAwait(false);
        return IsConnected;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // 幂等：通道可能被容器释放一次、又被外层 using / 测试再释放一次；
        // 下面会连带释放**外部注入**的传输层，重入就会双重释放。
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _loopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经释放
        }

        var loop = _loopTask;
        _loopTask = null;

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
        }

        await _gateway.StopAsync().ConfigureAwait(false);

        _gateway.Ready -= OnReady;
        _gateway.Dispatch -= OnDispatch;

        _loopCts?.Dispose();
        _startGate.Dispose();

        // ⚠️ 所有权约定：传输层是**构造时从外部注入的实例**（服务端注册里是 new ClientTransport(logger)，
        //    没有进 DI 容器 —— 容器不会替它收尸），所以**由本通道负责释放**。
        //    谁想把这个实例复用给第二个通道，必须先改这里，否则会双重释放（socket 已被置空）。
        //    接口已保证可异步释放（IWebSocketTransport : IAsyncDisposable），不需要再判 IDisposable。
        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 收尸失败不该把停机流程搅黄（socket 可能已被对端 / Reset 弄坏）
            _logger.Debug(ex, "释放 QQ 官方通道的传输层时出错");
        }
    }
}
