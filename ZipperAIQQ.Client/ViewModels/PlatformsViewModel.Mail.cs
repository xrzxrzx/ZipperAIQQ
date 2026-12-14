using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ZipperAIQQ.Client.Dto;
using ZipperAIQQ.Client.Services;

namespace ZipperAIQQ.Client.ViewModels;

public sealed partial class PlatformsViewModel : ObservableObject
{
    /// <summary>邮件账号卡（每张卡一个账号）。</summary>
    public ObservableCollection<MailAccountItem> MailAccounts { get; } = [];

    [ObservableProperty]
    public partial string MailStatus { get; set; } = string.Empty;

    /// <summary>账号为空时的引导文案（有卡就清空）。</summary>
    [ObservableProperty]
    public partial string MailEmptyHint { get; set; } = string.Empty;

    /// <summary>邮件通道当前状态文案（已启用 / 已停用 / 未知）。</summary>
    [ObservableProperty]
    public partial string MailChannelText { get; set; } = "邮件通道：状态未知（还没加载）";

    /// <summary>邮件总开关的运行时真值（<c>getPlatforms.mail.enabled</c>，可热改，不必重启）。</summary>
    [ObservableProperty]
    public partial bool MailEnabled { get; set; }

    /// <summary>
    /// 开关能不能动：**服务端没返回 mail 块（旧版本）→ false**。
    /// 宁可禁用并说明，也不摆一个假状态。
    /// </summary>
    [ObservableProperty]
    public partial bool MailSwitchAvailable { get; set; }

    /// <summary>开关自己的状态位（成功「已启用 / 已停用」、失败原因）。</summary>
    [ObservableProperty]
    public partial string MailSwitchStatus { get; set; } = string.Empty;

    /// <summary>汇总是否再交人设 agent 润色（<c>getPlatforms.mail.personaDigest</c>）。</summary>
    [ObservableProperty]
    public partial bool MailPersonaDigest { get; set; }

    /// <summary>人设润色开关的状态位。</summary>
    [ObservableProperty]
    public partial string MailPersonaDigestStatus { get; set; } = string.Empty;

    /// <summary>拉邮件账号；**失败保留旧卡片**，只更新状态文案。</summary>
    private async Task LoadMailAccountsAsync()
    {
        try
        {
            List<MailAccountDto> accounts =
                await _api.CallAsync<List<MailAccountDto>>("listMailAccounts")
                    .ConfigureAwait(true) ?? [];

            MailAccounts.Clear();
            foreach (var dto in accounts)
            {
                MailAccounts.Add(new MailAccountItem(dto));
            }

            MailEmptyHint = MailAccounts.Count == 0
                ? "还没有收信账号 —— 点右上角「新建账号」开始。"
                : string.Empty;
            MailStatus = "已加载";

            // 账号数 / lastError 会影响顶部「邮件」那块，顺手对齐
            RebuildOverviewChips();
        }
        catch (Exception ex)
        {
            MailStatus = $"加载账号失败：{ex.Message}";
            MailEmptyHint = MailAccounts.Count == 0 ? "账号列表加载失败（原因见上一行）" : string.Empty;
        }
    }

    /// <summary>邮件块：通道开关 + 人设润色的真值 + 账号兜底（账号仍以 listMailAccounts 为准）。</summary>
    private void ApplyMailBlock(MailPlatformDto? mail)
    {
        _mailBlock = mail;

        if (mail is null)
        {
            // 旧服务端：连 mail 块都没有 → 不知道真值，也不许假装知道
            MailSwitchAvailable = false;
            MailChannelText = "邮件通道：服务端未返回运行状态（旧版本）—— 开关不可用，只能改 server.yaml 后重启";
            return;
        }

        MailSwitchAvailable = true;
        MailEnabled = mail.Enabled;
        MailPersonaDigest = mail.PersonaDigest;
        ShowMailChannelState(mail.Enabled);

        // 正常情况下 listMailAccounts 已经填过；只有它失败（列表还空着）时才用这份兜底
        if (MailAccounts.Count == 0 && mail.Accounts.Count > 0)
        {
            foreach (var dto in mail.Accounts)
            {
                MailAccounts.Add(new MailAccountItem(dto));
            }

            MailEmptyHint = string.Empty;
        }
    }

    /// <summary>把「已启用 / 已停用」翻译成给人看的一句话（关闭的后果也写在这儿）。</summary>
    private void ShowMailChannelState(bool enabled) =>
        MailChannelText = enabled
            ? "邮件通道：已启用（运行时可热切，改完不必重启服务）"
            : "邮件通道：已停用 —— 关闭后不再连 IMAP 收信；已收的邮件与账号仍保留";

    /// <summary>
    /// 保存邮件开关（两个开关共用同一个 action 与 payload 形状）。
    /// 传 <c>null</c> 表示"该项不改"，与服务端的字段可省略语义一致。
    /// </summary>
    private Task<SaveMailResultDto?> SaveMailAsync(bool? enabled, bool? personaDigest) =>
        _api.CallAsync<SaveMailResultDto>("saveMail", new { enabled, personaDigest });

    /// <summary>
    /// 邮件总开关（<c>saveMail</c>，运行时热切）。失败**把开关拨回去**并把原因写出来；
    /// 旧服务端（未知 action = 404）额外说明"不支持运行时开关"，同时禁用开关。
    /// </summary>
    public async Task SetMailChannelEnabledAsync(bool enabled)
    {
        if (enabled == MailEnabled)
        {
            return;   // 没变就别打扰服务端
        }

        var previous = MailEnabled;
        MailEnabled = enabled;
        MailSwitchStatus = enabled ? "正在启用…" : "正在停用…";

        try
        {
            var result = await SaveMailAsync(enabled: enabled, personaDigest: null)
                .ConfigureAwait(true);

            // 以服务端回的真值为准（skipped = 本来就是这值，不算错）。
            // 同一次响应也会带 personaDigest —— 一起对齐，别让它与真实配置脱节。
            var actual = result?.Enabled ?? enabled;
            MailEnabled = actual;
            MailPersonaDigest = result?.PersonaDigest ?? MailPersonaDigest;
            ShowMailChannelState(actual);
            MailSwitchStatus = result?.Skipped == true
                ? $"没有变化（当前：{(actual ? "已启用" : "已停用")}）"
                : (actual ? "已启用邮件接入" : "已停用邮件接入");

            // 再拉一次平台总览回显（不自己猜服务端状态）
            await LoadPlatformsAsync().ConfigureAwait(true);
        }
        catch (ApiCallException ex) when (IsUnknownAction(ex))
        {
            MailEnabled = previous;
            ShowMailChannelState(previous);
            MailSwitchAvailable = false;   // 服务端没有这个能力了，别让用户再拨
            MailChannelText = "邮件通道：服务端不支持运行时开关（旧版本）—— 只能改 server.yaml 后重启";
            MailSwitchStatus = $"未保存：服务端没有 saveMail（{ex.Message}）";
        }
        catch (Exception ex)
        {
            MailEnabled = previous;
            ShowMailChannelState(previous);
            MailSwitchStatus = $"保存失败（已还原开关）：{ex.Message}";
        }
    }

    /// <summary>
    /// 「汇总再经人格润色」开关（<c>saveMail { personaDigest }</c>）。
    /// 与启用开关同一套处理：失败拨回 + 可见错误；旧服务端（404）直接说明"不支持"。
    /// </summary>
    public async Task SetMailPersonaDigestAsync(bool enabled)
    {
        if (enabled == MailPersonaDigest)
        {
            return;   // 没变就别打扰服务端
        }

        var previous = MailPersonaDigest;
        MailPersonaDigest = enabled;
        MailPersonaDigestStatus = "保存中…";

        try
        {
            var result = await SaveMailAsync(enabled: null, personaDigest: enabled)
                .ConfigureAwait(true);

            MailPersonaDigest = result?.PersonaDigest ?? enabled;
            MailEnabled = result?.Enabled ?? MailEnabled;
            ShowMailChannelState(MailEnabled);
            MailPersonaDigestStatus = result?.Skipped == true
                ? $"没有变化（当前：{(MailPersonaDigest ? "已开启" : "已关闭")}）"
                : (MailPersonaDigest
                    ? "已开启：汇总先交人设 agent 润色后再发"
                    : "已关闭：直接发汇总文本");

            await LoadPlatformsAsync().ConfigureAwait(true);
        }
        catch (ApiCallException ex) when (IsUnknownAction(ex))
        {
            MailPersonaDigest = previous;
            MailSwitchAvailable = false;
            MailChannelText = "邮件通道：服务端不支持运行时开关（旧版本）—— 只能改 server.yaml 后重启";
            MailPersonaDigestStatus = $"未保存：服务端没有 saveMail（{ex.Message}）";
        }
        catch (ApiCallException ex) when (ex.Message.Contains("需要 enabled", StringComparison.Ordinal))
        {
            // 半新半旧：saveMail 存在，但只认 enabled（今天之前部署的服务端）——
            // 重试也没用，直接把开关禁用并说清原因，别让用户一直拨。
            MailPersonaDigest = previous;
            MailPersonaDigestStatus =
                "未保存：服务端版本过旧（saveMail 还不认 personaDigest）—— 重新部署服务端后即可使用";
        }
        catch (Exception ex)
        {
            MailPersonaDigest = previous;
            MailPersonaDigestStatus = $"保存失败（已还原开关）：{ex.Message}";
        }
    }

    /// <summary>校验收信账号输入；返回错误文案，<c>null</c> = 通过。</summary>
    public static string? ValidateMailAccount(string address, string imapHost, double imapPort)
    {
        if (address.Length == 0 || !address.Contains('@') || address.Any(char.IsWhiteSpace))
        {
            return "邮箱地址不合法：要像 someone@qq.com，且不能有空格。";
        }

        if (imapHost.Length == 0 || imapHost.Any(char.IsWhiteSpace))
        {
            return "IMAP 主机不能为空，也不能有空格（如 imap.qq.com）。";
        }

        if (double.IsNaN(imapPort) || imapPort is < 1 or > 65535)
        {
            return "端口必须在 1~65535（IMAP 通常是 993）。";
        }

        return null;
    }

    /// <summary>
    /// 新建 / 编辑一个邮件账号。**<paramref name="secret"/> 为空 = 保留旧授权码**（合并语义）。
    /// </summary>
    /// <returns>成功与否 + 失败原因（对话框要用它决定是关掉还是留着继续改）。</returns>
    public async Task<(bool Ok, string Error)> SaveMailAccountAsync(
        string? id,
        string address,
        string displayName,
        string imapHost,
        int imapPort,
        bool useSsl,
        string username,
        string? secret,
        bool enabled)
    {
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["address"] = address,
                ["displayName"] = displayName,
                ["imapHost"] = imapHost,
                ["imapPort"] = imapPort,
                ["useSsl"] = useSsl,
                ["username"] = username,
                ["enabled"] = enabled,
            };

            if (!string.IsNullOrWhiteSpace(id))
            {
                payload["id"] = id;
            }

            if (!string.IsNullOrWhiteSpace(secret))
            {
                payload["secret"] = secret;   // 只有重填了才带（空 = 不改密文）
            }

            await _api.CallAsync<MailAccountDto>("saveMailAccount", payload).ConfigureAwait(true);
            await LoadMailAccountsAsync().ConfigureAwait(true);

            MailStatus = string.IsNullOrWhiteSpace(id) ? $"已新增 {address}" : $"已保存 {address}";
            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            MailStatus = $"保存失败：{ex.Message}";
            return (false, ex.Message);
        }
    }

    /// <summary>删除一个账号（配置与密文一起从服务端移除）。</summary>
    public async Task<bool> DeleteMailAccountAsync(MailAccountItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        try
        {
            await _api.CallAsync<object>("deleteMailAccount", new { id = item.Id }).ConfigureAwait(true);
            await LoadMailAccountsAsync().ConfigureAwait(true);

            MailStatus = $"已删除 {item.Address}";
            return true;
        }
        catch (Exception ex)
        {
            MailStatus = $"删除失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 立即收信。<c>syncMail</c> 是"全停再全起"的热重建：只校验这个账号存在，
    /// 实际**所有已启用账号都会重连** —— 文案要说清，免得以为只同步了一个。
    /// </summary>
    public async Task SyncMailAsync(MailAccountItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        try
        {
            MailStatus = $"正在触发同步（{item.Address}）…";
            await _api.CallAsync<object>("syncMail", new { accountId = item.Id }).ConfigureAwait(true);

            // 先刷新再写文案：LoadMailAccountsAsync 会把 MailStatus 重置成"已加载"
            await LoadMailAccountsAsync().ConfigureAwait(true);
            MailStatus = $"同步已触发（{item.Address}）：服务端会整体重连全部已启用账号，新邮件稍后出现在库里";
        }
        catch (Exception ex)
        {
            MailStatus = $"同步失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 卡片上的启用开关：只带 <c>id</c> + <c>enabled</c>（服务端没给的字段沿用库里的值）。
    /// 失败要把开关拨回去，不然界面在骗人。
    /// </summary>
    public async Task SetMailEnabledAsync(MailAccountItem item, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(item);

        var previous = item.Enabled;
        item.Enabled = enabled;

        try
        {
            await _api.CallAsync<MailAccountDto>("saveMailAccount", new { id = item.Id, enabled })
                .ConfigureAwait(true);

            MailStatus = enabled ? $"已启用 {item.Address}" : $"已停用 {item.Address}";
        }
        catch (Exception ex)
        {
            item.Enabled = previous;
            MailStatus = $"保存失败（已还原开关）：{ex.Message}";
        }
    }
}
