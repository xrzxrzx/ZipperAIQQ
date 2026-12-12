using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZipperAIQQ.Client.Dto;
using ZipperAIQQ.Client.Services;

namespace ZipperAIQQ.Client.ViewModels;

/// <summary>状态页 VM：连接信息 + 运行状态 + 重启入口（#36）+ QQ 官方平台凭据（B8）。</summary>
/// <remarks>
/// <b>为什么 QQ 的凭据入口在「状态」页而不是「第三方平台」页</b>：用户 2026-12-13 明确要求
/// 「QQ 是核心平台，不能算作第三方」—— 所以它既不是第三方平台标签里的第三个，
/// 也得有一个一眼能找到的位置。状态页本来就是"这台服务端现在什么状况"的地方，
/// 凭据是启动期配置、改完要重启，放在这里与「重启服务端」按钮天然相邻。
/// </remarks>
public sealed partial class StatusViewModel : ObservableObject
{
    private readonly ServerApiClient _api;
    private readonly AppSettings _settings;
    private readonly SessionsViewModel _sessions;

    public StatusViewModel(ServerApiClient api, AppSettings settings, SessionsViewModel sessions)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(sessions);

        _api = api;
        _settings = settings;
        _sessions = sessions;

        ServerUrl = settings.ServerUrl;
        Token = settings.Token;
    }

    [ObservableProperty]
    public partial string ServerUrl { get; set; } = ClientDefaults.ServerUrl;

    [ObservableProperty]
    public partial string Token { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusLine { get; set; } = "填好服务器地址后点「连接」。";

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    // ── QQ 官方平台（B8）──────────────────────────────────────────

    /// <summary>
    /// 要写入的 AppID（**留空 = 不改**）。
    /// </summary>
    /// <remarks>
    /// 不在加载时预填：<c>getQqBotStatus</c> 给的 AppID 是**打码**值，预填进输入框再点保存，
    /// 就会把 <c>1020…4567</c> 这串东西当 AppID 写进库 —— 一台机器人当场报废。
    /// 当前值改用下面那行只读文案显示，输入框只承载"我要换成的值"。
    /// </remarks>
    [ObservableProperty]
    public partial string QqBotAppId { get; set; } = string.Empty;

    /// <summary>AppSecret 密码框的内容（**留空 = 不改**；保存成功后立刻清空）。</summary>
    [ObservableProperty]
    public partial string QqBotSecret { get; set; } = string.Empty;

    /// <summary>secret 那一行的提示语（已配置 / 未配置）。</summary>
    [ObservableProperty]
    public partial string QqBotSecretHint { get; set; } = "未配置";

    /// <summary>当前凭据来源（已由界面配置 / 来自环境变量 / 未配置）。</summary>
    [ObservableProperty]
    public partial string QqBotSourceText { get; set; } = "未配置";

    /// <summary>当前生效的 AppID（打码）与通道状态，一行读完。</summary>
    [ObservableProperty]
    public partial string QqBotCurrentText { get; set; } = "还没连上服务端";

    /// <summary>保存结果 / 失败原因。</summary>
    [ObservableProperty]
    public partial string QqBotStatusLine { get; set; } = string.Empty;

    [RelayCommand]
    private async Task ConnectAsync()
    {
        try
        {
            _settings.ServerUrl = ServerUrl.Trim();
            _settings.Token = Token.Trim();
            _settings.Save();

            StatusLine = "连接中…";
            var data = await _api.CallAsync<PingDto>("ping").ConfigureAwait(true);
            if (data is null)
            {
                throw new InvalidOperationException("ping 没有返回数据。");
            }

            await LoadStatusCoreAsync().ConfigureAwait(true);

            // QQ 官方平台的凭据卡（B8）：只在这里和「刷新状态」时拉，
            // 不放进心跳（LoadStatusCoreAsync）—— 每 10 秒把输入框重置一遍，
            // 用户打到一半的 AppID 会被吃掉。
            await LoadQqBotAsync().ConfigureAwait(true);

            // 顺手拉一次会话列表：人设页要靠它出候选
            try
            {
                await _sessions.LoadSessionsCommand.ExecuteAsync(null).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"客户端异常：{ex}");
                // 会话列表拉不到不影响连接
            }

            StatusLine = $"已连接（服务端版本 {data.ServerVersion}）";
        }
        catch (Exception ex)
        {
            StatusLine = $"连接失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RefreshStatusAsync()
    {
        try
        {
            StatusLine = "刷新状态中…";
            await LoadStatusCoreAsync().ConfigureAwait(true);
            await LoadQqBotAsync().ConfigureAwait(true);
            StatusLine = "状态已刷新";
        }
        catch (Exception ex)
        {
            StatusLine = $"刷新状态失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 存 QQ 官方平台的 AppID / AppSecret（<c>setQqBotConfig</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 两个字段都是**留空 = 不改**（服务端契约如此）：想只换 secret 就只填 secret。
    /// 所以这里按"有没有填"决定发不发，而不是把空串发过去 —— 发空串与不发在服务端同义，
    /// 但少一个字段就少一次误解。
    /// </para>
    /// <para>
    /// 成功后**清空密码框并回填服务端给的 AppID**：前者是因为明文没有留在界面上的理由；
    /// 后者是因为这次回显的是**明文**（来自保存响应），与状态接口那个打码值不是一回事 ——
    /// 不趁这个机会把完整 AppID 摆在框里，用户下次改 secret 时又得重新敲一遍。
    /// </para>
    /// </remarks>
    [RelayCommand]
    private async Task SaveQqBotConfigAsync()
    {
        try
        {
            var payload = new Dictionary<string, string>(StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(QqBotAppId))
            {
                payload["appId"] = QqBotAppId.Trim();
            }

            if (!string.IsNullOrWhiteSpace(QqBotSecret))
            {
                payload["appSecret"] = QqBotSecret.Trim();
            }

            if (payload.Count == 0)
            {
                QqBotStatusLine = "没填任何要改的值：AppID / AppSecret 都是「留空 = 不改」。";
                return;
            }

            QqBotStatusLine = "保存中…";

            var result = await _api
                .CallAsync<SetQqBotConfigResultDto>("setQqBotConfig", payload)
                .ConfigureAwait(true);

            QqBotSecret = string.Empty;

            if (result is not null && !string.IsNullOrWhiteSpace(result.AppId))
            {
                QqBotAppId = result.AppId;
            }

            QqBotStatusLine = string.Equals(result?.Effective, "restart", StringComparison.OrdinalIgnoreCase)
                ? "已保存（AppSecret 已加密落库）。需要重启服务端生效 —— 用上面那张卡里的「重启服务端」。"
                : "已保存。";

            await LoadQqBotAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            QqBotStatusLine = $"保存失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 拉一次 QQ 官方平台的配置状态（<c>getQqBotStatus</c>）。
    /// </summary>
    /// <remarks>
    /// 失败**不往上抛**：旧服务端没有这个 action、或者这一段挂了，都不该把整张状态页变成一片红
    /// （连接卡与运行信息还能用）。失败只在卡片里留一句提示。
    /// </remarks>
    private async Task LoadQqBotAsync()
    {
        try
        {
            var data = await _api.CallAsync<QqBotStatusDto>("getQqBotStatus").ConfigureAwait(true);
            if (data is null)
            {
                QqBotStatusLine = "服务端没有返回 QQ 平台状态（getQqBotStatus 空响应）。";
                return;
            }

            QqBotSecretHint = data.HasSecret
                ? "已配置（不回显）：留空 = 不改"
                : "未配置：首次必须填 AppSecret（AppID 也要一起填）";

            QqBotSourceText = data.SecretSource switch
            {
                "db" => "已由界面配置（加密落库，重启后生效）",
                "env" => "来自环境变量 / YAML",
                "none" => "未配置",
                _ => "来源未知（旧服务端不返回 secretSource）",
            };

            var currentAppId = string.IsNullOrWhiteSpace(data.AppId) ? "（无）" : data.AppId;
            var channelState = !data.Available
                ? "通道未接入"
                : data.Connected ? "通道已连接" : "通道已接入，未连接";

            QqBotCurrentText =
                $"当前 AppID：{currentAppId}\n" +
                $"运行中配置：{(data.Configured ? "齐全" : "不齐（重启后才按库里的值走）")}　{channelState}";

            // 只清"上次的提示"，不留旧错误；成功拉到状态本身就是一条信息
            if (QqBotStatusLine.StartsWith("保存失败", StringComparison.Ordinal))
            {
                QqBotStatusLine = string.Empty;
            }
        }
        catch (Exception ex)
        {
            QqBotStatusLine = $"读不到 QQ 平台状态（旧服务端 / 未连接？）：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RestartServerAsync()
    {
        try
        {
            await _api.CallAsync<object>("restartServer").ConfigureAwait(true);
            StatusLine = "已请求重启服务端：约 0.5 秒后停止，由守护脚本重新拉起。";
        }
        catch (Exception ex)
        {
            StatusLine = $"重启失败：{ex.Message}";
        }
    }

    /// <summary>心跳用：静默刷新，失败不打扰用户。</summary>
    public async Task RefreshQuietAsync()
    {
        if (string.IsNullOrEmpty(StatusText))
        {
            return;
        }

        try
        {
            await LoadStatusCoreAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"客户端异常：{ex}");
            // 心跳失败由状态条体现
        }
    }

    private async Task LoadStatusCoreAsync()
    {
        var status = await _api.CallAsync<StatusDto>("getStatus").ConfigureAwait(true);
        if (status is null)
        {
            throw new InvalidOperationException("getStatus 没有返回数据。");
        }

        var uptime = TimeSpan.FromSeconds(status.UptimeSeconds);
        StatusText =
            $"模型：{status.Model}\n" +
            $"通道：{(status.ChannelConnected ? "已连接" : "未连接")}\n" +
            $"运行时长：{(int)uptime.TotalHours} 小时 {uptime.Minutes} 分\n" +
            $"会话数：{status.Sessions}\n" +
            $"待执行定时任务：{status.PendingTasks}\n" +
            $"监听地址：{status.HttpAddress}";
    }
}
