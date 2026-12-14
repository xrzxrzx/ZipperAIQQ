using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ZipperAIQQ.Client.Dto;

namespace ZipperAIQQ.Client.ViewModels;

public sealed partial class PlatformsViewModel : ObservableObject
{
    /// <summary>顶部接入状态（邮件 / 抖音两块，不用 getPlatforms.platforms）。</summary>
    public ObservableCollection<OverviewChipItem> OverviewChips { get; } = [];

    /// <summary>各平台的主人（I-4）：一行一个平台，未设置时明说。</summary>
    public ObservableCollection<PlatformInfoDto> PlatformOwners { get; } = [];

    [ObservableProperty]
    public partial string OverviewStatus { get; set; } = string.Empty;

    /// <summary>拉平台块（mail / douyin）；**失败保留旧值**，只更新状态文案。</summary>
    private async Task LoadPlatformsAsync()
    {
        PlatformsDto? data;
        try
        {
            data = await _api.CallAsync<PlatformsDto>("getPlatforms").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            OverviewStatus = $"接入状态加载失败：{ex.Message}（邮件账号不受影响；抖音配置需要新服务端）";

            // 别让抖音页停在"还没加载"这种含糊状态上 —— 说清是"没拿到"而不是"没连上"
            if (OverviewChips.Count == 0)
            {
                DouyinStateText = "抖音状态未知（getPlatforms 失败，见上方提示）";
                MailChannelText = "邮件通道：状态未知（getPlatforms 失败，不影响账号增删改）";
            }

            return;
        }

        if (data is null)
        {
            OverviewStatus = "接入状态：服务端没有返回数据。";
            return;
        }

        // 顶部两块只认 mail / douyin；getPlatforms.platforms（含 QQ）留给别的页用，这里不摆
        OverviewStatus = data.Mail is null && data.Douyin is null
            ? "服务端没返回邮件 / 抖音配置（旧版本？）—— 下面两个 Tab 仍可各自操作"
            : string.Empty;

        ApplyMailBlock(data.Mail);
        ApplyDouyinBlock(data.Douyin);
        RebuildOverviewChips();

        PlatformOwners.Clear();
        foreach (var platform in data.Platforms)
        {
            PlatformOwners.Add(platform);
        }
    }

    /// <summary>
    /// 顶部两块（邮件 / 抖音）的文案与状态点。**不使用 <c>getPlatforms.platforms</c>** ——
    /// 那里面是 QQ 之类的通道，本页只关心邮件与抖音。
    /// </summary>
    private void RebuildOverviewChips()
    {
        if (_mailBlock is null && _douyinBlock is null)
        {
            return;   // 一次都没拿到平台块：保持空，别编状态
        }

        OverviewChips.Clear();
        OverviewChips.Add(BuildMailChip());
        OverviewChips.Add(BuildDouyinChip());
    }

    private OverviewChipItem BuildMailChip()
    {
        if (_mailBlock is null)
        {
            return new OverviewChipItem("邮件", false, "状态未知（旧服务端）", string.Empty);
        }

        var count = MailAccounts.Count > 0 ? MailAccounts.Count : _mailBlock.Accounts.Count;
        var status = MailEnabled ? $"已启用（{count} 个账号）" : "已停用";

        // 任一账号有 lastError → 红灯提示（只取第一条，别把顶栏堆成日志）
        var firstError = MailAccounts.FirstOrDefault(a => a.HasError)?.LastError
            ?? _mailBlock.Accounts.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.LastError))?.LastError
            ?? string.Empty;

        return new OverviewChipItem(
            "邮件",
            MailEnabled,
            status,
            string.IsNullOrWhiteSpace(firstError) ? string.Empty : $"同步失败：{firstError}");
    }

    private OverviewChipItem BuildDouyinChip()
    {
        if (_douyinBlock is null)
        {
            return new OverviewChipItem("抖音", false, "状态未知（旧服务端）", string.Empty);
        }

        if (!DouyinEnabled)
        {
            return new OverviewChipItem("抖音", false, "未启用", string.Empty);
        }

        return DouyinConnected
            ? new OverviewChipItem(
                "抖音",
                true,
                string.IsNullOrWhiteSpace(DouyinSelfId) ? "已连入" : $"已连入（selfId={DouyinSelfId}）",
                string.Empty)
            : new OverviewChipItem("抖音", false, "未连入（等待 sidecar）", string.Empty);
    }
}
