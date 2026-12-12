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
        // 同一进程里 qq（NapCat）不能被 qqbot 的规则波及。
        var filter = Filter(new ChatFilterOptions
        {
            AlwaysAllow = ["qqbot:gA"],
            ScopeOnly = true,
        });

        Assert.True(filter.IsAllowed(Group("A", platform: "qqbot")));    // 清单内
        Assert.False(filter.IsAllowed(Group("B", platform: "qqbot")));   // 清单外 → 拒
        Assert.True(filter.IsAllowed(Group("B", platform: "qq")));       // qq 平台不受影响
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
}
