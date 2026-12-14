using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZipperAIQQ.Client.Dto;
using ZipperAIQQ.Client.Services;

namespace ZipperAIQQ.Client.ViewModels;

/// <summary>
/// 顶部「接入状态」里的一个点（**只有邮件 / 抖音**，QQ 不在这排里——
/// QQ 的连通状态归状态页，这页只管第三方平台）。
/// </summary>
/// <remarks>
/// 文案与红字都在构造时算好：模板只负责显示，不在 XAML 里做判断。
/// </remarks>
public sealed class OverviewChipItem
{
    public OverviewChipItem(string label, bool ok, string statusText, string errorText)
    {
        Label = label;
        Connected = ok;
        StatusText = statusText;
        ErrorText = errorText;
    }

    public string Label { get; }

    /// <summary>绿点：邮件看"是否启用"，抖音看"是否已连入"。</summary>
    public bool Connected { get; }

    /// <summary>x:Load 的第二根笔：不健康时显示灰点。</summary>
    public bool Offline => !Connected;

    public string StatusText { get; }

    public string ErrorText { get; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
}

/// <summary>
/// 邮件页的一张账号卡（<see cref="MailAccountDto"/> 的界面投影）。
/// </summary>
/// <remarks>
/// 服务端只给 <c>hasSecret</c>，这里也只有它 —— 凭据永远不进客户端内存。
/// <see cref="Enabled"/> 可被用户拨动，拨完立刻按"合并语义"保存（只带 id + enabled）。
/// </remarks>
public sealed partial class MailAccountItem : ObservableObject
{
    public MailAccountItem(MailAccountDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        Id = dto.Id;
        Address = dto.Address;
        DisplayName = dto.DisplayName ?? string.Empty;
        ImapHost = dto.ImapHost;
        ImapPort = dto.ImapPort;
        UseSsl = dto.UseSsl;
        Username = dto.Username ?? string.Empty;
        HasSecret = dto.HasSecret;
        LastSyncAt = dto.LastSyncAt;
        LastError = dto.LastError ?? string.Empty;
        Enabled = dto.Enabled;
    }

    public string Id { get; }

    public string Address { get; }

    public string DisplayName { get; }

    public string ImapHost { get; }

    public int ImapPort { get; }

    public bool UseSsl { get; }

    public string Username { get; }

    public bool HasSecret { get; }

    public long? LastSyncAt { get; }

    public string LastError { get; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    /// <summary>卡片副标题：**没有显示名就不显示**（不再用「未命名账号」占位）。</summary>
    public bool HasDisplayName => !string.IsNullOrWhiteSpace(DisplayName);

    public string SubtitleText => DisplayName;

    public string ImapText => $"{ImapHost}:{ImapPort} · {(UseSsl ? "SSL" : "明文")} · 用户 {Username}";

    public string SecretText => HasSecret ? "授权码：已配置（不回显）" : "授权码：未配置（收信需要它）";

    public string SyncText => LastSyncAt is { } ms && ms > 0
        ? $"最近同步：{DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime:MM-dd HH:mm:ss}"
        : "还没同步过";

    public bool HasError => !string.IsNullOrWhiteSpace(LastError);

    public string ErrorText => $"上次同步失败：{LastError}";
}

/// <summary>
/// 第三方平台接入配置页（S3-F）：邮件收信账号 + 抖音 sidecar 配置。
/// </summary>
/// <remarks>
/// <para>
/// 两条加载线**互不拖累**：邮件走已有的 <c>listMailAccounts</c>，平台总览 / 抖音走新的 <c>getPlatforms</c>。
/// 旧服务端没有 <c>getPlatforms</c> 时，邮件页照样能用，只是总览与抖音页给"需要新服务端"的提示。
/// </para>
/// <para>
/// 加载 / 保存失败一律**不清旧数据**，只把原因写到对应的状态位（页面看得见），符合"失败要响"。
/// </para>
/// </remarks>
public sealed partial class PlatformsViewModel : ObservableObject
{

    private const int DefaultSendTimeoutMs = 15_000;
    private const int DefaultMaxTextLength = 16_000;
    private const int DefaultQueryTimeoutMs = 10_000;

    /// <summary>登录二维码轮询间隔（契约：二维码要 1~3 秒才出来，2 秒一次够用又不吵）。</summary>
    private static readonly TimeSpan LoginPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>一次登录最多等多久（超时就停，提示用户重新点「登录」）。</summary>
    private static readonly TimeSpan LoginPollTimeout = TimeSpan.FromMinutes(3);

    /// <summary>轮询连续失败这么多次就停（别在服务端挂掉时无限打接口）。</summary>
    private const int MaxConsecutivePollFailures = 3;

    private readonly ServerApiClient _api;

    /// <summary>上一次拿到的 mail / douyin 块：开关与 chips 都要用它算文案（null = 旧服务端没给）。</summary>
    private MailPlatformDto? _mailBlock;
    private DouyinPlatformDto? _douyinBlock;

    /// <summary>登录轮询的取消源：切页 / 再次点登录 / 退出登录时取消。</summary>
    private CancellationTokenSource? _loginWatchCts;

    /// <summary>上一次画出来的二维码 base64：轮询时内容没变就不重复解码。</summary>
    private string _lastQrBase64 = string.Empty;

    /// <summary>当前二维码的图片流：换码 / 清码时释放，避免每次登录泄漏一个流。</summary>
    private Windows.Storage.Streams.InMemoryRandomAccessStream? _qrStream;

    /// <summary>滑块背景图的图片流（与二维码各自独立，别互相顶掉）。</summary>
    private Windows.Storage.Streams.InMemoryRandomAccessStream? _challengeStream;

    public PlatformsViewModel(ServerApiClient api)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
    }

    /// <summary>刷新页面（两个 Tab 一起刷）。</summary>
    [RelayCommand]
    private async Task LoadAsync()
    {
        await LoadMailAccountsAsync().ConfigureAwait(true);
        await LoadPlatformsAsync().ConfigureAwait(true);
    }

    /// <summary>「未知 action」= 旧服务端没这个接口（<c>ActionDispatcher</c> 统一回 404）。</summary>
    private static bool IsUnknownAction(ApiCallException ex) =>
        ex.Code == 404 && ex.Message.Contains("未知 action", StringComparison.Ordinal);
}
