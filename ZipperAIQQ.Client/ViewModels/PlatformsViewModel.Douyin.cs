using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using ZipperAIQQ.Client.Dto;
using ZipperAIQQ.Client.Services;

namespace ZipperAIQQ.Client.ViewModels;

public sealed partial class PlatformsViewModel : ObservableObject
{
    // ── 抖音配置卡 ────────────────────────────────────────────────
    [ObservableProperty]
    public partial bool DouyinEnabled { get; set; }

    /// <summary>用户这次输入的 token（**保存成功后立刻清空**，不在内存里留明文）。</summary>
    [ObservableProperty]
    public partial string DouyinTokenInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DouyinTokenStatus { get; set; } = "未配置";

    // 注：会话白名单已并入「人员与名单」（access.douyin.whitelist），本页不再有对应输入框

    // NumberBox 的 Value 是 double，所以这三个也保持 double，发请求时再取整
    [ObservableProperty]
    public partial double DouyinSendTimeoutMs { get; set; } = DefaultSendTimeoutMs;

    [ObservableProperty]
    public partial double DouyinMaxTextLength { get; set; } = DefaultMaxTextLength;

    [ObservableProperty]
    public partial double DouyinQueryTimeoutMs { get; set; } = DefaultQueryTimeoutMs;

    // ── 评论区回复（客户端可改，保存即生效）────────────────────────
    // 以前这几个只有 server.yaml 里的 douyin.comment* 能配（而且默认全关），界面上没有入口。
    private const int DefaultCommentReplyPerDay = 10;
    private const int DefaultCommentReplyIntervalSeconds = 30;
    private const int DefaultCommentTimeoutSeconds = 180;

    /// <summary>回评论写开关（关 = douyin_comment_reply 工具不出现）。</summary>
    [ObservableProperty]
    public partial bool DouyinCommentWriteEnabled { get; set; }

    /// <summary>是否记录评论区的 @ 通知。</summary>
    [ObservableProperty]
    public partial bool DouyinCommentNoticeEnabled { get; set; }

    /// <summary>收到评论 @ 时是否投给 Agent 自动回复（需同时打开写开关与通知）。</summary>
    [ObservableProperty]
    public partial bool DouyinCommentNoticeAutoReplyEnabled { get; set; }

    /// <summary>同一个人是否只回一次。</summary>
    [ObservableProperty]
    public partial bool DouyinCommentReplyOncePerTarget { get; set; } = true;

    /// <summary>评论回复日配额（NumberBox 用 double）。</summary>
    [ObservableProperty]
    public partial double DouyinCommentReplyPerDay { get; set; } = DefaultCommentReplyPerDay;

    /// <summary>两次评论回复的最小间隔（秒）。</summary>
    [ObservableProperty]
    public partial double DouyinCommentReplyIntervalSeconds { get; set; } = DefaultCommentReplyIntervalSeconds;

    /// <summary>单次评论请求（读评论 / 回评论）的超时秒数（5~600，默认 180）。</summary>
    [ObservableProperty]
    public partial double DouyinCommentTimeoutSeconds { get; set; } = DefaultCommentTimeoutSeconds;

    [ObservableProperty]
    public partial string DouyinStatus { get; set; } = string.Empty;

    /// <summary>
    /// 是否用浏览器底座（<c>douyin.driver = web</c>）。
    /// </summary>
    /// <remarks>
    /// 界面上只有一个开关而不是文本框：取值只有两个，写错的代价是"sidecar 连上了但不收发"
    /// （驱动闸门会拒），比任何自由输入都难查。
    /// </remarks>
    [ObservableProperty]
    public partial bool DouyinUseWebDriver { get; set; }

    // ── 抖音状态卡 ────────────────────────────────────────────────
    [ObservableProperty]
    public partial bool DouyinConnected { get; set; }

    [ObservableProperty]
    public partial bool DouyinOffline { get; set; } = true;

    [ObservableProperty]
    public partial string DouyinStateText { get; set; } = "还没加载";

    [ObservableProperty]
    public partial string DouyinEndpointText { get; set; } = ClientDefaults.DouyinEndpoint;

    /// <summary>抖音自己的账号 ID（顶部 chip 用；没连上时为空）。</summary>
    [ObservableProperty]
    public partial string DouyinSelfId { get; set; } = string.Empty;

    // ── 抖音登录 / 二维码 ─────────────────────────────────────────
    /// <summary><c>loginState</c> 的中文文案（online=已登录 / waitingQr=等待扫码 / …）。</summary>
    [ObservableProperty]
    public partial string DouyinLoginStateText { get; set; } = "未知";

    /// <summary>
    /// 「登录 / 退出」能不能点：**旧服务端（getPlatforms 里没有 loginState）→ false**，
    /// 这时按钮禁用并说明"不支持运行时登录管理"，不假装成功。
    /// </summary>
    [ObservableProperty]
    public partial bool DouyinLoginAvailable { get; set; }

    /// <summary>登录 / 退出的状态位（成功、等待、超时、失败原因都写这儿）。</summary>
    [ObservableProperty]
    public partial string DouyinLoginStatus { get; set; } = string.Empty;

    /// <summary>二维码图（base64 解出来的 PNG）；没二维码时为 null。</summary>
    [ObservableProperty]
    public partial ImageSource? DouyinQrImage { get; set; }

    /// <summary>有二维码才显示那块白底容器（x:Load 用；VM 不碰 Visibility）。</summary>
    [ObservableProperty]
    public partial bool DouyinHasQr { get; set; }

    // ── 抖音底座 / 浏览器体征（B1）────────────────────────────────
    /// <summary>底座驱动（<c>web</c> / <c>im</c>）的中文文案。</summary>
    [ObservableProperty]
    public partial string DouyinDriverText { get; set; } = "底座未知（还没握手）";

    /// <summary>浏览器体征文案（页面可用性 / 内存 / 上次动作）；im 底座时说明"不适用"。</summary>
    [ObservableProperty]
    public partial string DouyinBrowserText { get; set; } = string.Empty;

    // ── 登录挑战（短信 / 滑块）────────────────────────────────────
    /// <summary>当前挑战类型（<c>sms</c> / <c>slider</c>）；空 = 没有挑战。</summary>
    [ObservableProperty]
    public partial string DouyinChallengeKind { get; set; } = string.Empty;

    /// <summary>有挑战才显示那块面板（x:Load 用）。</summary>
    [ObservableProperty]
    public partial bool DouyinHasChallenge { get; set; }

    /// <summary>挑战说明（服务端给的人话 + 我们自己补的操作提示）。</summary>
    [ObservableProperty]
    public partial string DouyinChallengeHint { get; set; } = string.Empty;

    /// <summary>短信验证码输入（只对 sms 有意义）。</summary>
    [ObservableProperty]
    public partial string DouyinChallengeInput { get; set; } = string.Empty;

    /// <summary>滑块背景图（只对 slider 有意义）。</summary>
    [ObservableProperty]
    public partial ImageSource? DouyinChallengeImage { get; set; }

    /// <summary>挑战提交结果（成功 / 失败原因）。</summary>
    [ObservableProperty]
    public partial string DouyinChallengeStatus { get; set; } = string.Empty;

    /// <summary>抖音块：配置 + 连通状态。</summary>
    private void ApplyDouyinBlock(DouyinPlatformDto? douyin)
    {
        _douyinBlock = douyin;

        if (douyin is null)
        {
            DouyinConnected = false;
            DouyinOffline = true;
            DouyinSelfId = string.Empty;
            DouyinLoginStateText = "未知";
            DouyinLoginAvailable = false;
            DouyinLoginStatus = "服务端不支持运行时登录管理（旧版本）";
            DouyinStateText = "服务端未返回抖音配置（旧版本？抖音页需要新服务端）";
            DouyinEndpointText = ClientDefaults.DouyinEndpoint;
            return;
        }

        DouyinEnabled = douyin.Enabled;
        DouyinSelfId = douyin.SelfId ?? string.Empty;
        DouyinTokenStatus = douyin.TokenConfigured
            ? "已配置（不回显；要换就重填，留空 = 不改）"
            : "未配置（sidecar 与 Server 都必须配上同一个 token）";
        DouyinSendTimeoutMs = douyin.SendTimeoutMs > 0 ? douyin.SendTimeoutMs : DefaultSendTimeoutMs;
        DouyinMaxTextLength = douyin.MaxTextLength > 0 ? douyin.MaxTextLength : DefaultMaxTextLength;
        DouyinQueryTimeoutMs = douyin.QueryTimeoutMs > 0 ? douyin.QueryTimeoutMs : DefaultQueryTimeoutMs;

        // 旧服务端不返回 comment 块 → 给默认值（关闭状态），保存时服务端会忽略或按旧口径处理
        var comment = douyin.Comment;
        DouyinCommentWriteEnabled = comment?.WriteEnabled ?? false;
        DouyinCommentNoticeEnabled = comment?.NoticeEnabled ?? false;
        DouyinCommentNoticeAutoReplyEnabled = comment?.NoticeAutoReplyEnabled ?? false;
        DouyinCommentReplyOncePerTarget = comment?.ReplyOncePerTarget ?? true;
        DouyinCommentReplyPerDay = comment is { ReplyPerDay: > 0 } ? comment.ReplyPerDay : DefaultCommentReplyPerDay;
        DouyinCommentReplyIntervalSeconds = comment is { ReplyIntervalSeconds: >= 0 and var sec } ? sec : DefaultCommentReplyIntervalSeconds;
        DouyinCommentTimeoutSeconds = comment is { TimeoutSeconds: >= 5 and var timeout } ? timeout : DefaultCommentTimeoutSeconds;

        DouyinConnected = douyin.Connected;
        DouyinOffline = !douyin.Connected;
        DouyinStateText = douyin.Connected
            ? (string.IsNullOrWhiteSpace(douyin.SelfId) ? "sidecar 已连入" : $"sidecar 已连入 · selfId {douyin.SelfId}")
            : (douyin.Enabled ? "未连入（sidecar 还没连上来 / 登录态可能过期）" : "未启用（启用后 /ws/channel 才会监听）");
        DouyinEndpointText = string.IsNullOrWhiteSpace(douyin.Endpoint)
            ? ClientDefaults.DouyinEndpoint
            : douyin.Endpoint;

        // 登录态：**旧服务端的 douyin 块里没有 loginState（空串）** → 登录/退出按钮禁用
        DouyinUseWebDriver = string.Equals(douyin.Driver?.Trim(), "web", StringComparison.OrdinalIgnoreCase);
        DouyinDriverText = douyin.Driver?.Trim().ToLowerInvariant() switch
        {
            "web" => "web（浏览器底座）",
            "im" => "im（douyin-im 底座）",
            _ => "底座未知（sidecar 还没握手）",
        };

        DouyinBrowserText = douyin.Browser is { } browser
            ? $"页面 {BrowserPageLabel(browser.Page)}｜渲染堆 {browser.MemoryMb} MB｜上次动作：{browser.LastAction ?? "-"}"
              + (string.IsNullOrWhiteSpace(browser.Note) ? string.Empty : $"｜备注：{browser.Note}")
            : (string.Equals(douyin.Driver, "web", StringComparison.OrdinalIgnoreCase)
                ? "浏览器体征还没上报（sidecar 刚起或页面没起来）"
                : "浏览器体征仅 web 底座有（当前不是 web）");

        // 被拒的说明必须显示：否则用户只看到"连不上"，根本想不到是 driver 配错了
        if (!string.IsNullOrWhiteSpace(douyin.DriverRejectNote))
        {
            DouyinStateText = $"已拒绝一条 sidecar 连接：{douyin.DriverRejectNote}";
        }

        DouyinLoginStateText = LoginStateLabel(douyin.LoginState);
        DouyinLoginAvailable = !string.IsNullOrWhiteSpace(douyin.LoginState);
        if (!DouyinLoginAvailable)
        {
            DouyinLoginStatus = "服务端不支持运行时登录管理（旧版本）";
        }
    }

    // ── 抖音登录 / 退出（getDouyinLogin / startDouyinLogin / logoutDouyin）──

    /// <summary>停掉登录轮询：切页、页面卸载、再次点「登录」、退出登录时都要调。</summary>
    public void StopDouyinLoginWatch() => _loginWatchCts?.Cancel();

    /// <summary>
    /// 「登录（显示二维码）」：先通知 sidecar 开始登录，然后每 2 秒轮询 <c>getDouyinLogin</c>；
    /// 二维码出来就显示，<c>state = online</c> 停；最多 3 分钟、连续失败 3 次也停。
    /// </summary>
    [RelayCommand]
    private async Task DouyinLoginAsync()
    {
        StopDouyinLoginWatch();   // 上一次还在轮询就先掐掉，避免两路并发

        var cts = new CancellationTokenSource();
        _loginWatchCts = cts;
        var token = cts.Token;

        DouyinLoginStatus = "正在发起登录…";

        try
        {
            var start = await _api.CallAsync<DouyinLoginDto>("startDouyinLogin", null, token)
                .ConfigureAwait(true);

            await ApplyLoginAsync(start).ConfigureAwait(true);

            if (IsOnline(start))
            {
                DouyinLoginStatus = "已登录";
                await LoadPlatformsAsync().ConfigureAwait(true);
                return;
            }

            await PollLoginAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 切页 / 再点一次 / 退出登录打断的 —— 正常流程，不打扰用户
        }
        catch (ApiCallException ex) when (IsUnknownAction(ex))
        {
            DouyinLoginAvailable = false;
            DouyinLoginStatus = "服务端不支持运行时登录管理（旧版本）";
        }
        catch (Exception ex)
        {
            DouyinLoginStatus = $"登录失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loginWatchCts, cts))
            {
                _loginWatchCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>「退出登录」：只退出抖音登录态，sidecar 进程继续跑。</summary>
    [RelayCommand]
    private async Task DouyinLogoutAsync()
    {
        try
        {
            DouyinLoginStatus = "正在退出登录…";
            var result = await _api.CallAsync<DouyinLogoutResultDto>("logoutDouyin")
                .ConfigureAwait(true);

            // 先停轮询：否则下一次轮询会把状态又刷回「等待扫码」
            StopDouyinLoginWatch();
            ClearQr();
            DouyinLoginStateText = LoginStateLabel(result?.State ?? "loggedOut");
            DouyinLoginStatus = result?.LoggedOut == true
                ? "已退出登录（sidecar 进程仍在运行）"
                : "退出请求已发送";

            await LoadPlatformsAsync().ConfigureAwait(true);
        }
        catch (ApiCallException ex) when (IsUnknownAction(ex))
        {
            StopDouyinLoginWatch();
            DouyinLoginAvailable = false;
            DouyinLoginStatus = "服务端不支持运行时登录管理（旧版本）";
        }
        catch (Exception ex)
        {
            DouyinLoginStatus = $"退出登录失败：{ex.Message}";
        }
    }

    /// <summary>每 2 秒拉一次登录态，直到 online / 超时 / 连续失败 / 被取消。</summary>
    private async Task PollLoginAsync(CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow + LoginPollTimeout;
        var failures = 0;

        while (!token.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                await Task.Delay(LoginPollInterval, token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }

            try
            {
                var info = await _api.CallAsync<DouyinLoginDto>("getDouyinLogin", null, token)
                    .ConfigureAwait(true);

                failures = 0;
                await ApplyLoginAsync(info).ConfigureAwait(true);

                if (IsOnline(info))
                {
                    DouyinLoginStatus = "已登录";
                    await LoadPlatformsAsync().ConfigureAwait(true);   // 顶部 chip / 连接状态同步
                    return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                DouyinLoginStatus = $"轮询登录状态失败（第 {failures} 次）：{ex.Message}";
                if (failures >= MaxConsecutivePollFailures)
                {
                    DouyinLoginStatus = $"登录状态轮询已停止（连续失败 {failures} 次）：{ex.Message}";
                    return;
                }
            }
        }

        if (!token.IsCancellationRequested)
        {
            DouyinLoginStatus = "等二维码超时（3 分钟）—— 可以再点一次「登录」";
        }
    }

    /// <summary>把一次登录态响应铺到界面：中文文案、selfId、二维码。</summary>
    private async Task ApplyLoginAsync(DouyinLoginDto? info)
    {
        if (info is null)
        {
            return;
        }

        DouyinLoginStateText = LoginStateLabel(info.State);

        if (!string.IsNullOrWhiteSpace(info.SelfId))
        {
            DouyinSelfId = info.SelfId.Trim();
        }

        if (string.Equals(info.State, "error", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(info.Message))
        {
            DouyinLoginStatus = $"登录出错：{info.Message}";
        }

        await ApplyChallengeAsync(info.Challenge).ConfigureAwait(true);

        if (string.Equals(info.State, "loggedOut", StringComparison.OrdinalIgnoreCase))
        {
            ClearQr();
            ClearChallenge();
            return;
        }

        // 登录成功：二维码已经没用了，主动清掉（否则界面会一直挂着那张"过期码"，
        // 视觉上也分不清到底登没登上）
        if (string.Equals(info.State, "online", StringComparison.OrdinalIgnoreCase))
        {
            ClearQr();
            ClearChallenge();
            return;
        }

        if (!string.IsNullOrWhiteSpace(info.QrcodeBase64))
        {
            await SetQrAsync(info.QrcodeBase64).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// base64(PNG) → <see cref="BitmapImage"/>。
    /// ⚠️ WinUI3 **不支持** <c>BitmapImage.UriSource = "data:image/png;base64,…"</c>，
    /// 必须解成字节，经 <see cref="InMemoryRandomAccessStream"/> + <see cref="BitmapImage.SetSourceAsync"/>。
    /// </summary>
    private async Task SetQrAsync(string base64)
    {
        // 等待扫码期间二维码是同一张 —— 每 2 秒重解码一次纯属浪费，内容没变就直接返回
        if (DouyinHasQr && string.Equals(base64, _lastQrBase64, StringComparison.Ordinal))
        {
            return;
        }

        var stream = new InMemoryRandomAccessStream();
        try
        {
            var bytes = Convert.FromBase64String(base64);
            var writer = new DataWriter(stream);
            writer.WriteBytes(bytes);
            await writer.StoreAsync();     // WinRT 的 IAsyncOperation 可以直接 await
            await writer.FlushAsync();
            writer.DetachStream();         // 先脱离，否则 writer.Dispose 会把流一起关掉
            writer.Dispose();

            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);

            // 上一张码的流现在没人读了，换新的同时释放旧的
            _qrStream?.Dispose();
            _qrStream = stream;

            _lastQrBase64 = base64;
            DouyinQrImage = image;
            DouyinHasQr = true;
        }
        catch (FormatException ex)
        {
            stream.Dispose();
            DouyinLoginStatus = $"二维码解码失败（base64 不合法）：{ex.Message}";
        }
        catch (Exception ex)
        {
            stream.Dispose();
            DouyinLoginStatus = $"二维码显示失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 把服务端给的挑战铺到界面：短信弹输入框、滑块显示背景图。
    /// 没有挑战就收起面板（**不残留上一次的提示**，否则用户会以为是新问题）。
    /// </summary>
    private async Task ApplyChallengeAsync(DouyinChallengeDto? challenge)
    {
        if (challenge is null || string.IsNullOrWhiteSpace(challenge.Kind))
        {
            ClearChallenge();
            return;
        }

        var kind = challenge.Kind.Trim().ToLowerInvariant();
        DouyinChallengeKind = kind;
        DouyinHasChallenge = true;
        DouyinChallengeHint = kind switch
        {
            "sms" => challenge.Hint ?? "输入手机收到的验证码",
            "slider" => $"给缺口水平偏移（像素）：{challenge.Hint ?? "拖到缺口位置"}",
            _ => challenge.Hint ?? "按提示完成人机校验",
        };

        if (kind == "slider" && !string.IsNullOrWhiteSpace(challenge.BgBase64))
        {
            await SetChallengeImageAsync(challenge.BgBase64!).ConfigureAwait(true);
        }
        else if (kind == "sms")
        {
            // 短信挑战不需要图：把上一张滑块图释放掉，别留着占内存
            ClearChallengeImage();
        }
    }

    private void ClearChallenge()
    {
        DouyinHasChallenge = false;
        DouyinChallengeKind = string.Empty;
        DouyinChallengeHint = string.Empty;
        DouyinChallengeInput = string.Empty;
        ClearChallengeImage();
    }

    private void ClearChallengeImage()
    {
        _challengeStream?.Dispose();
        _challengeStream = null;
        DouyinChallengeImage = null;
    }

    /// <summary>滑块背景图 base64 → BitmapImage（WinUI3 不支持 data: URI，必须走流）。</summary>
    private async Task SetChallengeImageAsync(string base64)
    {
        var stream = new InMemoryRandomAccessStream();
        try
        {
            var bytes = Convert.FromBase64String(base64);
            var writer = new DataWriter(stream);
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
            writer.Dispose();

            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);

            _challengeStream?.Dispose();
            _challengeStream = stream;
            DouyinChallengeImage = image;
        }
        catch (Exception ex)
        {
            stream.Dispose();
            DouyinChallengeStatus = $"挑战图片显示失败：{ex.Message}";
        }
    }

    /// <summary>提交挑战答案（短信码 / 滑块偏移）；成功后按返回的登录态刷新界面。</summary>
    [RelayCommand]
    private async Task SubmitDouyinChallengeAsync()
    {
        var kind = DouyinChallengeKind;
        var value = DouyinChallengeInput.Trim();
        if (kind.Length == 0)
        {
            DouyinChallengeStatus = "当前没有等待回填的挑战";
            return;
        }

        if (value.Length == 0)
        {
            DouyinChallengeStatus = kind == "slider" ? "请先填缺口偏移（像素）" : "请先填验证码";
            return;
        }

        try
        {
            DouyinChallengeStatus = "提交中…";
            var payload = new Dictionary<string, object?>
            {
                ["kind"] = kind,
                ["value"] = value,
            };

            var info = await _api.CallAsync<DouyinLoginDto>("submitDouyinChallenge", payload)
                .ConfigureAwait(true);

            DouyinChallengeInput = string.Empty;
            await ApplyLoginAsync(info).ConfigureAwait(true);

            DouyinChallengeStatus = IsOnline(info)
                ? "已登录"
                : "已提交（若仍未通过，等服务端给出新的挑战）";

            if (IsOnline(info))
            {
                await LoadPlatformsAsync().ConfigureAwait(true);
            }
        }
        catch (ApiCallException ex) when (IsUnknownAction(ex))
        {
            DouyinChallengeStatus = "服务端不支持挑战回填（旧版本）";
        }
        catch (Exception ex)
        {
            DouyinChallengeStatus = $"提交失败：{ex.Message}";
        }
    }

    /// <summary>浏览器页面状态 → 中文。</summary>
    private static string BrowserPageLabel(string? page) => page?.Trim().ToLowerInvariant() switch
    {
        "ok" => "可用",
        "recycling" => "正在回收重建",
        "crashed" => "已崩溃（会自动重建）",
        "closed" => "已关闭",
        _ => "未知",
    };

    private void ClearQr()
    {
        _qrStream?.Dispose();
        _qrStream = null;
        DouyinQrImage = null;
        DouyinHasQr = false;
        _lastQrBase64 = string.Empty;
    }

    private static bool IsOnline(DouyinLoginDto? info) =>
        string.Equals(info?.State, "online", StringComparison.OrdinalIgnoreCase);

    /// <summary>登录态 → 中文文案；未知值原样显示（方便以后加状态）。</summary>
    private static string LoginStateLabel(string? state) => state?.Trim().ToLowerInvariant() switch
    {
        "online" => "已登录",
        "waitingqr" => "等待扫码",
        "loggedout" => "已退出登录",
        "error" => "出错（见下）",
        "unknown" or null or "" => "未知",
        _ => state!.Trim(),
    };

    /// <summary>保存抖音配置：`token` 留空 = 不改；保存成功后清掉输入框里的明文。</summary>
    [RelayCommand]
    private async Task SaveDouyinAsync()
    {
        try
        {
            DouyinStatus = "保存中…";

            var payload = new Dictionary<string, object?>
            {
                ["enabled"] = DouyinEnabled,
                // 会话白名单不在这里配（2026-10-28 合并到「人员与名单」的 access.douyin.whitelist）
                ["sendTimeoutMs"] = ToPositiveInt(DouyinSendTimeoutMs, DefaultSendTimeoutMs),
                ["maxTextLength"] = ToPositiveInt(DouyinMaxTextLength, DefaultMaxTextLength),
                ["queryTimeoutMs"] = ToPositiveInt(DouyinQueryTimeoutMs, DefaultQueryTimeoutMs),
                // 底座驱动：web（浏览器 sidecar）/ im（douyin-im sidecar）
                ["driver"] = DouyinUseWebDriver ? "web" : "im",
                // 评论区回复（客户端可改）
                ["commentWriteEnabled"] = DouyinCommentWriteEnabled,
                ["commentNoticeEnabled"] = DouyinCommentNoticeEnabled,
                ["commentNoticeAutoReplyEnabled"] = DouyinCommentNoticeAutoReplyEnabled,
                ["commentReplyOncePerTarget"] = DouyinCommentReplyOncePerTarget,
                ["commentReplyPerDay"] = ToPositiveInt(DouyinCommentReplyPerDay, DefaultCommentReplyPerDay),
                ["commentReplyIntervalSeconds"] = ToNonNegativeInt(DouyinCommentReplyIntervalSeconds, DefaultCommentReplyIntervalSeconds),
                ["commentTimeoutSeconds"] = Math.Clamp(ToPositiveInt(DouyinCommentTimeoutSeconds, DefaultCommentTimeoutSeconds), 5, 600),
            };

            var token = DouyinTokenInput.Trim();
            if (token.Length > 0)
            {
                // 空串 / 不传 = 不改（契约），所以只有真有输入才放进 payload
                payload["token"] = token;
            }

            var result = await _api.CallAsync<SaveDouyinResultDto>("saveDouyin", payload)
                .ConfigureAwait(true);

            DouyinTokenInput = string.Empty;   // 成功地落库了，明文不留在界面里
            DouyinConnected = result?.Connected == true;
            DouyinOffline = !DouyinConnected;
            DouyinStatus = result?.Changed is { Count: > 0 } changed
                ? $"已保存：{string.Join("、", changed)}"
                : "已保存（没有变化）";

            // 回显 enabled / tokenConfigured / connected（别自己猜服务端到底存了什么）
            await LoadPlatformsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // 失败：输入框里的 token 保留，用户不用重打
            DouyinStatus = $"保存失败：{ex.Message}";
        }
    }

    /// <summary>逗号分隔（半角 / 全角都认）→ 列表。</summary>

    /// <summary>NumberBox 的 double → 正整数字段（0 / NaN 用默认值兜底，别把 0 发下去）。</summary>
    private static int ToPositiveInt(double value, int fallback)
    {
        if (double.IsNaN(value) || value < 1)
        {
            return fallback;
        }

        return value > int.MaxValue ? int.MaxValue : (int)Math.Round(value);
    }

    /// <summary>NumberBox 的 double → 非负整数字段（间隔可以是 0 = 不限；NaN / 负数用默认值兜底）。</summary>
    private static int ToNonNegativeInt(double value, int fallback)
    {
        if (double.IsNaN(value) || value < 0)
        {
            return fallback;
        }

        return value > int.MaxValue ? int.MaxValue : (int)Math.Round(value);
    }
}
