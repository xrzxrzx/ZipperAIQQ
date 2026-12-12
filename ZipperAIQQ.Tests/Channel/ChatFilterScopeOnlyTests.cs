using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// 平台级「群聊只在放行清单内」（<see cref="ChatFilterOptions.ScopeOnly"/>）。
/// </summary>
/// <remarks>
/// <para>
/// 存在理由（B3 追加，2026-12-12）：官方 QQ 平台**没有群成员列表 / 好友列表**（实测 400 / 404），
/// 「主人所在的群」只能靠客户端维护放行清单。但清单若只写进 <c>AlwaysAllow</c>，
/// 它只是**额外放行** —— 白/黑名单都为空时等于全放行，清单就白配了。
/// </para>
/// <para>
/// 本类钉住三件事：① 清单外**群**被拒；② **私聊不受影响**（否则陌生人认领、
/// 主人日常对话都会被挡在路由之外）；③ 黑名单与显式模式仍然优先。
/// </para>
/// </remarks>
public sealed class ChatFilterScopeOnlyTests
{
    /// <summary>按 `qqbot` 平台构造：构造函数的默认平台是 `qq`，不显式指定就查不到这个 bucket。</summary>
    private static ChatFilter Filter(ChatFilterOptions options) => new(options, "qqbot");

    private static ChatRef Group(string id, string platform = "qqbot") =>
        new() { Platform = platform, Type = ChatType.Group, Id = id };

    private static ChatRef Private(string id, string platform = "qqbot") =>
        new() { Platform = platform, Type = ChatType.Private, Id = id };

    [Fact]
    public void ScopeOnly_rejects_group_outside_the_allow_list()
    {
        var filter = Filter(new ChatFilterOptions
        {
            AlwaysAllow = ["qqbot:gA"],
            ScopeOnly = true,
        });

        Assert.True(filter.IsAllowed(Group("A")));
        Assert.False(filter.IsAllowed(Group("B")));   // ← 清单外：这就是 A-13
    }

    [Fact]
    public void ScopeOnly_does_not_touch_private_chats()
    {
        // 私聊必须保持可用：陌生人第一次私聊就是认领入口，挡掉就永远没法认领主人。
        var filter = Filter(new ChatFilterOptions
        {
            AlwaysAllow = ["qqbot:gA"],
            ScopeOnly = true,
        });

        Assert.True(filter.IsAllowed(Private("stranger")));
    }

    [Fact]
    public void ScopeOnly_off_keeps_legacy_behaviour()
    {
        // 清单为空时不启用（迁移后立刻可用），此时仍是"白/黑名单都空 = 全放行"。
        var filter = Filter(new ChatFilterOptions { AlwaysAllow = [] });

        Assert.True(filter.IsAllowed(Group("any")));
    }

    [Fact]
    public void Whitelist_entry_also_passes_under_scope_only()
    {
        // 用户可能同时配了白名单：两者任一命中都算"清单内"，避免"两条都配了就全废"。
        var filter = Filter(new ChatFilterOptions
        {
            Whitelist = ["qqbot:gW"],
            AlwaysAllow = ["qqbot:gA"],
            ScopeOnly = true,
        });

        Assert.True(filter.IsAllowed(Group("A")));
        Assert.True(filter.IsAllowed(Group("W")));
        Assert.False(filter.IsAllowed(Group("Z")));
    }

    [Fact]
    public void Blacklist_still_wins_over_scope_only()
    {
        var filter = Filter(new ChatFilterOptions
        {
            Blacklist = ["qqbot:gA"],
            AlwaysAllow = ["qqbot:gA"],
            ScopeOnly = true,
        });

        Assert.False(filter.IsAllowed(Group("A")));
    }

    [Fact]
    public void Explicit_mode_still_wins_over_scope_only()
    {
        // 显式白名单模式是更严的规则，ScopeOnly 不该改变它（空名单 = 全不收）。
        var filter = Filter(new ChatFilterOptions
        {
            Mode = ChatListMode.Whitelist,
            Entries = ["qqbot:gM"],
            AlwaysAllow = ["qqbot:gA"],
            ScopeOnly = true,
        });

        Assert.True(filter.IsAllowed(Group("M")));
        Assert.False(filter.IsAllowed(Group("A")));   // 显式模式只认 Entries
    }

    [Fact]
    public void ScopeOnly_is_per_platform()
    {
        // 同一进程里抖音不能被 qqbot 的规则波及（B6 之后 QQ 只剩 qqbot 一个平台，
        // 所以这里换成另一个真实平台；口径与原来完全一致：ScopeOnly 按平台分桶）。
        var filter = Filter(new ChatFilterOptions
        {
            AlwaysAllow = ["qqbot:gA"],
            ScopeOnly = true,
        });

        Assert.True(filter.IsAllowed(Group("A", platform: "qqbot")));    // 清单内
        Assert.False(filter.IsAllowed(Group("B", platform: "qqbot")));   // 清单外 → 拒
        Assert.True(filter.IsAllowed(Group("B", platform: "douyin")));   // 抖音不受影响
    }

    [Fact]
    public void UpdateScopeOnly_toggles_at_runtime()
    {
        var filter = new ChatFilter();
        var group = Group("A");

        Assert.True(filter.IsAllowed(group));

        filter.UpdateAlwaysAllow("qqbot", ["qqbot:gA"]);
        filter.UpdateScopeOnly("qqbot", true);
        Assert.True(filter.IsAllowed(group));
        Assert.False(filter.IsAllowed(Group("B")));

        filter.UpdateScopeOnly("qqbot", false);
        Assert.True(filter.IsAllowed(Group("B")));   // 关掉即回到旧语义
    }

    [Fact]
    public void Update_keeps_scope_only_so_saving_a_list_cannot_reopen_everything()
    {
        // P1-1（实际缺陷）：客户端保存白/黑名单走的是 ChatFilter.Update，
        // 而它只传 Mode / Entries / AlwaysAllow —— ScopeOnly 是 bool、默认 false。
        // 旧实现整桶替换 → 「清单外群不回」被静默重置成 false → 退回全放行，
        // 直到 OwnerScopeResolver 下次 refresh（最长 10 分钟）。方向是往"放开"走。
        var filter = Filter(new ChatFilterOptions
        {
            AlwaysAllow = ["qqbot:gA"],
            ScopeOnly = true,
        });

        Assert.False(filter.IsAllowed(Group("B")));

        // 等价于客户端在「人员与名单」页保存了一份黑名单（调用方只传这两项）
        filter.Update("qqbot", new ChatFilterOptions
        {
            Blacklist = ["qqbot:gZ"],
            AlwaysAllow = filter.AlwaysAllow("qqbot").ToList(),
        });

        Assert.False(filter.IsAllowed(Group("B")));   // ← 清单外**仍然**拒（这就是修的那一条）
        Assert.True(filter.IsAllowed(Group("A")));    // 清单内照旧放行
        Assert.False(filter.IsAllowed(Group("Z")));   // 新存的黑名单也生效
    }

    [Fact]
    public void Update_never_switches_scope_only_back_on_by_itself()
    {
        // 反向也不能沾：开关的唯一入口是 UpdateScopeOnly。
        // 否则"保存名单"会顺手打开一个用户没点过的开关，同样属于静默改判据。
        var filter = Filter(new ChatFilterOptions { AlwaysAllow = ["qqbot:gA"] });

        filter.Update("qqbot", new ChatFilterOptions { AlwaysAllow = ["qqbot:gA"] });

        Assert.True(filter.IsAllowed(Group("B")));   // 仍是旧语义（全放行）

        filter.UpdateScopeOnly("qqbot", true);
        Assert.False(filter.IsAllowed(Group("B")));

        // 关掉之后，再存名单也不会把它"救回来"
        filter.UpdateScopeOnly("qqbot", false);
        filter.Update("qqbot", new ChatFilterOptions { Blacklist = ["qqbot:gZ"] });
        Assert.True(filter.IsAllowed(Group("B")));
    }
}
