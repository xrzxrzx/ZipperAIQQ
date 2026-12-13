using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZipperAIQQ.Client.Dto;
using ZipperAIQQ.Client.Services;

namespace ZipperAIQQ.Client.ViewModels;

/// <summary>
/// 人员与名单页：主人 / 管理员 + 白名单 / 黑名单（#14 #19 #20 #22 #23 #24 #26 #27）。
/// </summary>
/// <remarks>
/// 两张卡各一个保存：人员（权限）与名单（接收过滤）本来就是两件事。
/// 候选用「显示名」给用户看，保存时再映射回账号 / 会话 ID。
/// <para>
/// S3-C（C6）：人员与名单按平台分开配置。页面顶部一个平台下拉，切换就整体重拉
/// （主人 / 管理员 / 名单 / 候选），保存时都带上当前平台。
/// </para>
/// <para>
/// B8：**主人候选改从私聊会话列表里选**（<see cref="OwnerOption"/>）。B6 之后 QQ 走官方平台，
/// 官方平台没有好友列表接口，原来那套「搜好友昵称」永远是空的 —— 主人明明配着，界面却像没配。
/// </para>
/// </remarks>
public sealed partial class AccessViewModel : ObservableObject
{
    private readonly ServerApiClient _api;
    private readonly Dictionary<string, string> _adminDisplayToId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessionDisplayToId = new(StringComparer.Ordinal);

    /// <summary>下拉框标签 → 平台代码（界面显示标签，请求要代码）。</summary>
    private readonly Dictionary<string, string> _platformLabelToCode = new(StringComparer.Ordinal);

    /// <summary>上一次成功加载的平台标签——切换失败要退回它。</summary>
    private string _lastGoodPlatform = PlatformLabel(PlatformCatalog.ActiveQqPlatform);

    /// <summary>正在同步平台下拉时，别把 <see cref="SelectedPlatform"/> 的变化当成用户切换。</summary>
    private bool _applyingPlatform;

    public AccessViewModel(ServerApiClient api)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
        // B7 ②：种子是**当前生效的** QQ 平台（qqbot），不是契约缺省的 qq ——
        //        种子会被当成请求平台发给服务端，用 qq 等于一进来就停在下线平台上。
        _platformLabelToCode[PlatformLabel(PlatformCatalog.ActiveQqPlatform)] = PlatformCatalog.ActiveQqPlatform;
    }

    /// <summary>可选平台（界面标签）。首次响应回来前先放生效平台，下拉不会空着。</summary>
    public ObservableCollection<string> Platforms { get; } = [PlatformLabel(PlatformCatalog.ActiveQqPlatform)];

    [ObservableProperty]
    public partial string SelectedPlatform { get; set; } = PlatformLabel(PlatformCatalog.ActiveQqPlatform);

    /// <summary>平台行右侧的状态 / 错误提示；成功且无话说时为空（不占地方）。</summary>
    [ObservableProperty]
    public partial string PlatformStatus { get; set; } = string.Empty;

    /// <summary>当前选中的平台代码（下拉框里是标签，请求要代码）。</summary>
    private string CurrentPlatform =>
        string.IsNullOrWhiteSpace(SelectedPlatform)
            ? PlatformCatalog.ActiveQqPlatform
            : _platformLabelToCode.GetValueOrDefault(SelectedPlatform, PlatformCatalog.ActiveQqPlatform);

    /// <summary>主人候选 = 当前平台的私聊会话（按最后消息时间倒序）。</summary>
    public ObservableCollection<OwnerOption> OwnerOptions { get; } = [];

    /// <summary>当前选中的主人候选；<c>null</c> = 还没配 / 没选。</summary>
    [ObservableProperty]
    public partial OwnerOption? SelectedOwner { get; set; }

    /// <summary>主人候选的读取提示（读失败 / 一个私聊会话都没有）；空串不占地方。</summary>
    [ObservableProperty]
    public partial string OwnerStatus { get; set; } = string.Empty;

    /// <summary>x:Load 用：没话说时整行不生成。</summary>
    public bool HasOwnerStatus => OwnerStatus.Length > 0;

    partial void OnOwnerStatusChanged(string value) => OnPropertyChanged(nameof(HasOwnerStatus));

    public ObservableCollection<string> AdminCandidates { get; } = [];

    /// <summary>已选管理员（显示名）。</summary>
    public ObservableCollection<string> AdminsSelected { get; } = [];

    public ObservableCollection<string> ListCandidates { get; } = [];

    /// <summary>已选白名单条目（显示名）。</summary>
    public ObservableCollection<string> WhitelistSelected { get; } = [];

    /// <summary>已选黑名单条目（显示名）。**H-4 起界面不再使用**（保留以兼容旧逻辑）。</summary>
    public ObservableCollection<string> BlacklistSelected { get; } = [];

    /// <summary>模式下拉（H-4：一份名单 + 一个开关）。</summary>
    public ObservableCollection<string> ModeOptions { get; } = ["白名单模式", "黑名单模式"];

    [ObservableProperty]
    public partial string SelectedModeDisplay { get; set; } = "黑名单模式";

    /// <summary>界面标签 → 服务端模式名。</summary>
    private string ModeCode => SelectedModeDisplay == "白名单模式" ? "Whitelist" : "Blacklist";

    [ObservableProperty]
    public partial string AlwaysAllowText { get; set; } = "—";

    [ObservableProperty]
    public partial string PeopleStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ListStatus { get; set; } = string.Empty;

    /// <summary>服务端要求二次确认（拉黑管理员）。</summary>
    [ObservableProperty]
    public partial bool NeedsAdminConfirm { get; set; }

    [ObservableProperty]
    public partial string ConfirmMessage { get; set; } = string.Empty;

    /// <summary>用户在上方下拉里换了平台 → 用新平台整体重拉；失败退回原选择并给可见错误。</summary>
    partial void OnSelectedPlatformChanged(string value)
    {
        if (_applyingPlatform || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        _ = SwitchPlatformAsync(value);
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        var error = await LoadForPlatformAsync(CurrentPlatform).ConfigureAwait(true);
        if (error is not null)
        {
            PeopleStatus = $"加载失败：{error}";
            PlatformStatus = $"加载失败：{error}";
            return;
        }

        PeopleStatus = "已加载";
        ListStatus = "已加载";
        PlatformStatus = string.Empty;
    }

    /// <summary>
    /// 切平台：**先拉数据，成功了才改选择**——失败时旧数据还在、下拉也退回原来那项，
    /// 同时把原因写到 <see cref="PlatformStatus"/>，不静默。
    /// </summary>
    private async Task SwitchPlatformAsync(string label)
    {
        var previous = _lastGoodPlatform;
        // 三级兜底：① 标签→代码映射 ② 标签本身就是代码（qq / douyin）③ 当前生效平台（qqbot）
        // 之前只查映射，映射没建好时切"抖音"会静默退回 qq —— 表现就是"抖音页显示 QQ 好友"。
        // B7 ②：第三级从 qq 改成 qqbot —— 退回到一条已下线的通道，失败会被盖成"加载成功但空空如也"。
        var code =
            _platformLabelToCode.GetValueOrDefault(label)
            ?? (label.Equals("qq", StringComparison.OrdinalIgnoreCase) ? "qq"
                : label.Equals("douyin", StringComparison.OrdinalIgnoreCase) ? "douyin"
                : PlatformCatalog.ActiveQqPlatform);

        PlatformStatus = $"正在切到 {label}…";
        var error = await LoadForPlatformAsync(code).ConfigureAwait(true);
        if (error is null)
        {
            PlatformStatus = $"已切到 {label}";
            return;
        }

        _applyingPlatform = true;
        try
        {
            SelectedPlatform = previous;
        }
        finally
        {
            _applyingPlatform = false;
        }

        PlatformStatus = $"切换平台失败（{label}）：{error}——已保持 {previous}";
    }

    /// <summary>
    /// 按指定平台拉一次 <c>getAccess</c> 并整体刷新；**成功才动数据**，
    /// 失败时旧的主人 / 名单 / 候选原样留着，由调用方决定怎么提示。
    /// </summary>
    /// <returns><c>null</c> = 成功；否则是可显示的错误原因。</returns>
    private async Task<string?> LoadForPlatformAsync(string platformCode, bool keepCandidates = false)
    {
        try
        {
            var data = await _api
                .CallAsync<AccessDto>("getAccess", new PlatformQueryDto { Platform = platformCode })
                .ConfigureAwait(true);

            if (data is null)
            {
                return "服务端没有返回数据。";
            }

            // 主人候选（私聊会话）与主人昵称各有自己的失败面：
            // 拉开一次不影响整页加载，读失败只让下拉空着 + 一行可见提示。
            var (sessions, sessionsError) = await LoadOwnerSessionsAsync().ConfigureAwait(true);
            var (owner, ownerError) = await LoadOwnerAsync(platformCode).ConfigureAwait(true);

            Apply(data, platformCode, keepCandidates, sessions, owner);
            // 用**候选条数**判空（会话总数不为 0、但全是群聊时下拉照样是空的）
            OwnerStatus = BuildOwnerStatus(sessionsError, ownerError, OwnerOptions.Count);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>拉一遍 <c>listSessions</c>（主人候选的数据源）；失败返回空列表 + 原因。</summary>
    private async Task<(List<SessionDto> Sessions, string? Error)> LoadOwnerSessionsAsync()
    {
        try
        {
            // 服务端 <c>listSessions</c> 的 limit 上限是 500；取满，别让老会话被截掉
            var list = await _api
                .CallAsync<List<SessionDto>>("listSessions", new { limit = 500 })
                .ConfigureAwait(true);

            return (list ?? [], null);
        }
        catch (Exception ex)
        {
            return ([], ex.Message);
        }
    }

    /// <summary>
    /// 拉一遍 <c>getOwner</c>：拿 <c>ownerId</c> 回显 + <c>ownerName</c>（保存时回填，别把昵称抹掉）。
    /// </summary>
    private async Task<(OwnerDto? Owner, string? Error)> LoadOwnerAsync(string platformCode)
    {
        try
        {
            return (await _api
                .CallAsync<OwnerDto>("getOwner", new PlatformQueryDto { Platform = platformCode })
                .ConfigureAwait(true), null);
        }
        catch (Exception ex)
        {
            // 拿不到只影响「主人昵称」这一个显示位；主人本身还由 getAccess 的 ownerId 兜着
            return (null, ex.Message);
        }
    }

    /// <summary>主人候选区的提示语：先报读取失败（按轻重），再报"一个私聊会话都没有"。</summary>
    private static string BuildOwnerStatus(string? sessionsError, string? ownerError, int candidateCount)
    {
        if (!string.IsNullOrWhiteSpace(sessionsError))
        {
            return $"读取私聊列表失败：{sessionsError}——下拉可能为空";
        }

        if (!string.IsNullOrWhiteSpace(ownerError))
        {
            return $"读取当前主人失败：{ownerError}——昵称可能显示为空";
        }

        return candidateCount > 0
            ? string.Empty
            : "还没有聊过的私聊会话 —— 让要设为主人的账号先给它发一条消息，它就会出现在这里。";
    }

    /// <summary>把一次 <c>getAccess</c>（+ 私聊会话 / 主人回显）的结果铺到界面上。</summary>
    /// <param name="data"><c>getAccess</c> 的 data。</param>
    /// <param name="requestedPlatform">本次请求带的平台码。</param>
    /// <param name="keepCandidates">
    /// <c>true</c> = **不动候选集合**，只刷新选中项（保存名单 / 管理员之后用）。
    /// </param>
    /// <param name="sessions">主人的候选来源（<c>listSessions</c> 的私聊会话）。</param>
    /// <param name="owner">主人回显（<c>getOwner</c>；拿不到时退回 <paramref name="data"/> 的 ownerId）。</param>
    /// <remarks>
    /// 保存不改变「候选有哪些人」，却会把候选集合整个 Clear + Add —— 那会让
    /// <c>MultiSelectList</c> 重建 <c>ItemsSource</c>，ListView 立刻滚回顶部，
    /// 长列表下根本没法接着操作（问题记录 05 #2）。
    /// <para>
    /// 主人下拉**不受 <paramref name="keepCandidates"/> 影响**：它是个 ComboBox（没有滚动位置问题），
    /// 而且候选来自会话列表，与 <c>getAccess</c> 的候选人是两回事。
    /// </para>
    /// </remarks>
    private void Apply(
        AccessDto data,
        string requestedPlatform,
        bool keepCandidates,
        IReadOnlyList<SessionDto> sessions,
        OwnerDto? owner)
    {
        SyncPlatforms(data, requestedPlatform);

        if (!keepCandidates)
        {
            _adminDisplayToId.Clear();
            AdminCandidates.Clear();
            _sessionDisplayToId.Clear();
            ListCandidates.Clear();

            foreach (var candidate in data.Candidates)
            {
                _adminDisplayToId[candidate.Display] = candidate.UserId;
                AdminCandidates.Add(candidate.Display);

                // ⚠️ 这里以前写死 "qq"：切到抖音后白名单条目会变成 qqp…（2026-10-28 实测）
                var sessionId = $"{requestedPlatform}:p{candidate.UserId}";
                var display = $"私聊 · {candidate.Nickname}（{sessionId}）";
                _sessionDisplayToId[display] = sessionId;
                ListCandidates.Add(display);
            }

            foreach (var group in data.GroupCandidates)
            {
                _sessionDisplayToId[group.Display] = group.SessionId;
                ListCandidates.Add(group.Display);
            }
        }

        // 主人：getOwner 的 ownerId 优先（与 getAccess 同源，多一道兜底），昵称只用于显示 / 回填
        RebuildOwnerOptions(
            requestedPlatform,
            sessions,
            FirstNonEmpty(owner?.OwnerId, data.OwnerId),
            owner?.OwnerName);

        // 管理员：好友候选 + 已有值（可能不在候选里）
        SyncSelection(
            AdminsSelected,
            data.Admins
                .Select(admin => ResolveDisplay(AdminCandidates, _adminDisplayToId, admin, $"账号 {admin}"))
                .ToList());

        // H-4：一份名单 + 显式模式；旧服务端没给 mode/entries 时按双名单折算
        var mode = string.IsNullOrWhiteSpace(data.Mode)
            ? (data.Whitelist.Count > 0 ? "Whitelist" : "Blacklist")
            : data.Mode;
        SelectedModeDisplay = mode == "Whitelist" ? "白名单模式" : "黑名单模式";

        var entries = data.Entries.Count > 0
            ? data.Entries
            : (mode == "Whitelist" ? data.Whitelist : data.Blacklist);

        SyncSelection(
            WhitelistSelected,
            entries
                .Select(entry => ResolveDisplay(ListCandidates, _sessionDisplayToId, entry, entry))
                .ToList());

        SyncSelection(BlacklistSelected, []);

        AlwaysAllowText = data.AlwaysAllow.Count == 0
            ? "（服务端未返回 —— 可能是旧版本；本地新服务端会显示主人私聊与所在群）"
            : string.Join("、", data.AlwaysAllow);
    }

    /// <summary>
    /// 重建主人下拉：当前平台的私聊会话 + （不在列表里的）当前主人占位行，并选中当前主人。
    /// </summary>
    /// <remarks>
    /// 列表没变就不动集合并原样保留选中项 —— ComboBox 的 <c>ItemsSource</c> 一换，
    /// 选中项会被重建成"另一个对象"，<c>SelectedItem</c> 就对不上了。
    /// </remarks>
    private void RebuildOwnerOptions(
        string platformCode,
        IReadOnlyList<SessionDto> sessions,
        string? ownerId,
        string? ownerName)
    {
        var desired = OwnerOption.Build(sessions, platformCode, ownerId, ownerName);
        if (!OwnerOptions.SequenceEqual(desired, OwnerOptionComparer.Instance))
        {
            OwnerOptions.Clear();
            foreach (var option in desired)
            {
                OwnerOptions.Add(option);
            }
        }

        var wanted = string.IsNullOrWhiteSpace(ownerId) ? string.Empty : ownerId.Trim();
        SelectedOwner = wanted.Length == 0
            ? null
            : OwnerOptions.FirstOrDefault(o => string.Equals(o.ChatId, wanted, StringComparison.Ordinal));
    }

    private static string? FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first : (string.IsNullOrWhiteSpace(second) ? null : second);

    /// <summary>按内容比较主人候选（<see cref="OwnerOption"/> 是引用类型，默认比较没用）。</summary>
    private sealed class OwnerOptionComparer : IEqualityComparer<OwnerOption>
    {
        public static readonly OwnerOptionComparer Instance = new();

        public bool Equals(OwnerOption? x, OwnerOption? y) =>
            ReferenceEquals(x, y) || (x is not null && x.SameAs(y));

        public int GetHashCode(OwnerOption obj) => HashCode.Combine(obj.ChatId, obj.Display, obj.Detail, obj.Nickname);
    }

    /// <summary>
    /// 同步平台下拉：服务端回显优先，没回显就用请求时带的平台；
    /// **旧服务端不返回 <c>platforms</c> 时退化成只有当前生效平台，不报错**。
    /// </summary>
    private void SyncPlatforms(AccessDto data, string requestedPlatform)
    {
        var effective = string.IsNullOrWhiteSpace(data.Platform)
            ? requestedPlatform
            : data.Platform.Trim();

        // 去重 + 保证回显的平台一定能选中（服务端理论上不会重复，防一手）。
        // B7 ②：顺序由客户端的 KnownOrder 决定（服务端给的是注册顺序，抖音先注册），
        //        去重也一并交给 PlatformCatalog.Order —— 它大小写不敏感，与标签同口径。
        List<string> codes = data.Platforms.Count > 0
            ? PlatformCatalog.Order(data.Platforms)
            : [effective];
        if (!codes.Contains(effective, StringComparer.OrdinalIgnoreCase))
        {
            codes = [.. codes, effective];
        }

        var labels = codes.Select(PlatformLabel).ToList();
        if (!Platforms.SequenceEqual(labels, StringComparer.Ordinal))
        {
            _applyingPlatform = true;
            try
            {
                Platforms.Clear();
                _platformLabelToCode.Clear();
                foreach (var code in codes)
                {
                    var label = PlatformLabel(code);
                    _platformLabelToCode[label] = code;
                    if (!Platforms.Contains(label))
                    {
                        Platforms.Add(label);
                    }
                }
            }
            finally
            {
                _applyingPlatform = false;
            }
        }

        var wanted = PlatformLabel(effective);
        if (!string.Equals(SelectedPlatform, wanted, StringComparison.Ordinal))
        {
            _applyingPlatform = true;
            try
            {
                SelectedPlatform = wanted;
            }
            finally
            {
                _applyingPlatform = false;
            }
        }

        _lastGoodPlatform = wanted;
    }

    /// <summary>平台代码 → 界面标签；空值按默认平台，未知平台原样显示。</summary>
    private static string PlatformLabel(string code) => PlatformCatalog.LabelOf(code);

    /// <summary>把 ID 转成显示名；候选里没有就补一条「原值」。</summary>
    private static string ResolveDisplay(
        ObservableCollection<string> candidates,
        Dictionary<string, string> map,
        string value,
        string fallbackLabel)
    {
        var display = map.FirstOrDefault(kv => kv.Value == value).Key;
        if (!string.IsNullOrEmpty(display))
        {
            return display;
        }

        display = fallbackLabel;
        map[display] = value;
        candidates.Add(display);
        return display;
    }

    /// <summary>
    /// 内容一样就不动集合。
    /// </summary>
    /// <remarks>
    /// 每次 <c>Clear + Add</c> 都会让 <c>MultiSelectList</c> 重建选中项，
    /// 选中项一重建就 <c>ScrollIntoView</c> —— 表现就是「点一下就跳/保存就回顶」（问题记录 05 #2）。
    /// </remarks>
    private static void SyncSelection(ObservableCollection<string> target, IReadOnlyList<string> desired)
    {
        if (target.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return;
        }

        target.Clear();
        foreach (var item in desired)
        {
            target.Add(item);
        }
    }

    [RelayCommand]
    private async Task SavePeopleAsync()
    {
        try
        {
            // 保存的是「当前下拉选中的平台」的人员，别的平台不受影响（S3-C）
            var platform = CurrentPlatform;

            // 主人：选中值就是该私聊会话的 ChatId（QQ 官方平台 = openid），不动服务端契约
            var owner = SelectedOwner;
            if (owner is not null && !string.IsNullOrWhiteSpace(owner.ChatId))
            {
                await _api.CallAsync<object>("setOwner", new SetOwnerRequestDto
                {
                    Platform = platform,
                    UserId = owner.ChatId,
                    Nickname = owner.Nickname,
                }).ConfigureAwait(true);
            }

            var admins = AdminsSelected
                .Select(display => _adminDisplayToId.GetValueOrDefault(display))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();

            // 请求体刻意只带本次要改的字段（部分更新语义），所以还是匿名对象
            var result = await _api.CallAsync<SaveResultDto>("setAccess", new { platform, admins })
                .ConfigureAwait(true);

            PeopleStatus = result?.Skipped == true ? "无变化" : "人员已保存";
        }
        catch (ApiCallException ex) when (ex.Code == 409)
        {
            // 管理员在黑名单里：交给页面弹确认，用户确认后调 SaveListsAsync(true)
            NeedsAdminConfirm = true;
            ConfirmMessage = ex.Message;
            PeopleStatus = "需要确认：有管理员在黑名单里";
        }
        catch (Exception ex)
        {
            PeopleStatus = $"保存失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 保存两份名单；<paramref name="confirmDemote"/> = true 表示用户已确认「剥夺管理员并拉黑」。
    /// </summary>
    public async Task<bool> SaveListsAsync(bool confirmDemote = false)
    {
        try
        {
            var entries = Map(_sessionDisplayToId, WhitelistSelected);

            var result = await _api.CallAsync<SaveResultDto>("setAccess", new
            {
                platform = CurrentPlatform,
                mode = ModeCode,
                entries,
                confirmDemoteAdmins = confirmDemote,
            }).ConfigureAwait(true);

            NeedsAdminConfirm = false;
            ListStatus = result?.Skipped == true ? "无变化" : "名单已保存";

            // 只刷新选中项，**不重建候选**：重建会让列表滚回顶部（问题记录 05 #2）。
            var error = await LoadForPlatformAsync(CurrentPlatform, keepCandidates: true).ConfigureAwait(true);
            if (error is not null)
            {
                ListStatus = $"已保存，但刷新选择失败：{error}";
            }

            return true;
        }
        catch (ApiCallException ex) when (ex.Code == 409)
        {
            NeedsAdminConfirm = true;
            ConfirmMessage = ex.Message;
            ListStatus = "需要确认：有管理员在黑名单里";
            return false;
        }
        catch (Exception ex)
        {
            ListStatus = $"保存失败：{ex.Message}";
            return false;
        }
    }

    private static List<string> Map(
        Dictionary<string, string> map,
        ObservableCollection<string> selected) =>
        selected
            .Select(display => map.TryGetValue(display, out var value) ? value : display)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct()
            .ToList();
}
