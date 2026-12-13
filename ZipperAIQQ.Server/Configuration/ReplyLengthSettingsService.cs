using Microsoft.Extensions.Hosting;
using Serilog;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Configuration;

/// <summary>
/// 把 <c>reply.length*</c> 的运行期值同步到**正在被 Agent 使用的那一个**
/// <see cref="ReplyLengthOptions"/> 实例上（A-22：不重启就生效）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么用轮询而不是"写入时通知"：条数的写入路径是通用的
/// <c>setSettings</c>（数值参数白名单之一），它不认识预算这层；
/// 而 <see cref="ReplyLengthOptions"/> 是 Agent 池构建时就被捕获的引用，
/// 没有"读的时候顺便刷一次"的钩子。2 秒一次的点查换来"改完立刻看效果"，值得。
/// </para>
/// <para>
/// 真正改值的是 <see cref="ReplyLengthOptions.Apply"/>（原子替换快照），
/// 这里只负责"什么时候去读"。读失败沿用当前值，不影响正在进行的对话。
/// </para>
/// </remarks>
public sealed class ReplyLengthSettingsService : BackgroundService
{
    /// <summary>轮询间隔。够短（改完 2 秒内生效）又不会把库敲出噪音。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly IRuntimeSettingsStore _settings;
    private readonly ReplyLengthOptions _live;
    private readonly ReplyLengthConfig _startup;
    private readonly ILogger _logger;

    public ReplyLengthSettingsService(
        IRuntimeSettingsStore settings,
        ReplyLengthOptions live,
        ServerOptions options,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _settings = settings;
        _live = live;
        _startup = options.ReplyLength;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // 读配置失败不该把后台服务打死（也不该影响对话）
                _logger.Warning(ex, "读取回复条数预算失败，沿用当前值");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var config = await ReplyLengthSettings.ReadAsync(_settings, _startup, ct).ConfigureAwait(false);

        if (!_live.Apply(config))
        {
            return;
        }

        _logger.Information(
            "回复条数预算已生效：短 {ShortChars} 字/{ShortMessages} 条、正常 {NormalChars} 字/{NormalMessages} 条、" +
            "长 {LongChars} 字/{LongMessages} 条",
            config.Short.MaxChars, config.Short.MaxMessages,
            config.Normal.MaxChars, config.Normal.MaxMessages,
            config.Long.MaxChars, config.Long.MaxMessages);
    }
}
