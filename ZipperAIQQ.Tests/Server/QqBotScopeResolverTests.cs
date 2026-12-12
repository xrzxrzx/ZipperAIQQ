using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Server.Identity;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// 主人放行范围的两条路径（B3）：<c>qqbot</c> 读**手工放行清单**，<c>qq</c> 仍扫群成员。
/// </summary>
/// <remarks>
/// <para>
/// 这一组用例守的是两件事：新平台按清单放行（⑤），以及**旧平台行为一个字都没变**（⑥ 回归）。
/// 第六条尤其重要：NapCat 的回切能力全靠它 —— 顺手把 qq 的扫描改成读清单，
/// 用户切回去就会发现"主人在群里收不到消息"，而且没有任何报错。
/// </para>
/// <para>
/// <c>qqbot</c> 的假目录故意**照抄真实实现的脾气**（好友 / 群 / 群成员一律
/// <see cref="NotSupportedException"/>，B0 §3.5 实测 400 / 404）：
/// 只要解析器还敢调它们，用例就会炸在这里，而不是等上线才发现。
/// </para>
/// </remarks>
public sealed class QqBotScopeResolverTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private const string OwnerOpenId = "3F739E1F2C733620681C1483CFBC9B04";
    private const string GroupA = "11112222333344445555666677778888";
    private const string GroupB = "99990000AAAABBBBCCCCDDDDEEEEFFFF";

    [Fact]
    public async Task Qqbot_scope_list_marks_listed_groups_and_skips_others()
    {
        var settings = new MemorySettings();
        await settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), OwnerOpenId);
        await settings.SetAsync(
            AccessKeys.ScopeGroups(QqBotOwnerBinding.Platform), $"{GroupA},{GroupB}");

        var filter = new ChatFilter();
        var resolver = new OwnerScopeResolver(settings, RegistryOfQqBotOnly(), filter, Logger);

        await resolver.RefreshAsync();

        var allow = filter.AlwaysAllow(QqBotOwnerBinding.Platform);

        // ⑤ 命中：清单里的群 + 主人私聊
        Assert.Contains($"qqbot:g{GroupA}", allow);
        Assert.Contains($"qqbot:g{GroupB}", allow);
        Assert.Contains($"qqbot:p{OwnerOpenId}", allow);

        // ⑤ 未命中：清单里没有的群不进「主人放行」
        Assert.DoesNotContain("qqbot:gDEADBEEF", allow);
        Assert.Equal(3, allow.Count);
    }

    [Fact]
    public async Task Qqbot_without_scope_list_falls_back_to_owner_private_only()
    {
        var settings = new MemorySettings();
        await settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), OwnerOpenId);

        var filter = new ChatFilter();
        var resolver = new OwnerScopeResolver(settings, RegistryOfQqBotOnly(), filter, Logger);

        await resolver.RefreshAsync();

        // 清单为空 = 还没人放行任何群：只保证主人私聊（"失败/未配置只降级到私聊"的老精神）
        Assert.Equal([$"qqbot:p{OwnerOpenId}"], filter.AlwaysAllow(QqBotOwnerBinding.Platform).ToArray());
    }

    [Fact]
    public async Task Blacklisted_group_stays_out_of_the_allow_list()
    {
        var settings = new MemorySettings();
        await settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), OwnerOpenId);
        await settings.SetAsync(AccessKeys.ScopeGroups(QqBotOwnerBinding.Platform), $"{GroupA},{GroupB}");

        // 黑名单优先（D75）：清单和黑名单打架时，黑名单赢
        var filter = new ChatFilter(
            new ChatFilterOptions { Blacklist = [$"qqbot:g{GroupB}"] },
            QqBotOwnerBinding.Platform);

        var resolver = new OwnerScopeResolver(settings, RegistryOfQqBotOnly(), filter, Logger);
        await resolver.RefreshAsync();

        var allow = filter.AlwaysAllow(QqBotOwnerBinding.Platform);
        Assert.Contains($"qqbot:g{GroupA}", allow);
        Assert.DoesNotContain($"qqbot:g{GroupB}", allow);
    }

    [Fact]
    public async Task Qqbot_never_calls_the_unsupported_directory_methods()
    {
        var settings = new MemorySettings();
        await settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), OwnerOpenId);
        await settings.SetAsync(AccessKeys.ScopeGroups(QqBotOwnerBinding.Platform), GroupA);

        // 假目录的两个方法都会抛（真实 QqBotChannel 就是这样），走到它们用例就失败
        var directory = new QqBotDirectory();
        var filter = new ChatFilter();
        var resolver = new OwnerScopeResolver(
            settings,
            new ContactDirectoryRegistry(
                new Dictionary<string, IContactDirectory> { [QqBotOwnerBinding.Platform] = directory }),
            filter,
            Logger);

        await resolver.RefreshAsync();

        Assert.Equal(0, directory.GroupScanAttempts);
        Assert.Contains($"qqbot:g{GroupA}", filter.AlwaysAllow(QqBotOwnerBinding.Platform));
    }

    [Fact]
    public async Task Scope_only_stays_on_when_every_listed_group_is_blacklisted()
    {
        // P1-1b（方向性缺口）：开关的判据必须是「**清单非空**」，
        // 不能是「清单里能放行的群数」—— 后者已经被黑名单剔过一遍。
        // 旧写法在「清单里的群全被拉黑」时计数为 0 → ScopeOnly 翻成 false →
        // **其余所有群全放行**。黑名单只该让那几个群更严，不该顺手把整个世界放开。
        var settings = new MemorySettings();
        await settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), OwnerOpenId);
        await settings.SetAsync(AccessKeys.ScopeGroups(QqBotOwnerBinding.Platform), GroupA);

        var filter = new ChatFilter(
            new ChatFilterOptions { Blacklist = [$"qqbot:g{GroupA}"] },
            QqBotOwnerBinding.Platform);

        var resolver = new OwnerScopeResolver(settings, RegistryOfQqBotOnly(), filter, Logger);
        await resolver.RefreshAsync();

        // 被拉黑的那个群当然不放行
        Assert.DoesNotContain($"qqbot:g{GroupA}", filter.AlwaysAllow(QqBotOwnerBinding.Platform));

        // 但"群聊只在清单内"必须仍然成立：清单外的新群不能被顺手放开
        Assert.False(filter.IsAllowed(Group(QqBotOwnerBinding.Platform, "SOMETHINGELSE")));

        // 主人私聊不受这个开关影响（认领与日常对话都在私聊）
        Assert.True(filter.IsAllowed(new ChatRef
        {
            Platform = QqBotOwnerBinding.Platform,
            Type = ChatType.Private,
            Id = OwnerOpenId,
        }));
    }

    [Fact]
    public async Task Scope_only_stays_off_while_the_list_is_empty()
    {
        // 反向：清单为空 = 还没人放行任何群 → 保持旧语义（迁移后立刻可用），
        // 否则"刚切到官方通道"就会变成一条群消息都收不到。
        var settings = new MemorySettings();
        await settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), OwnerOpenId);

        var filter = new ChatFilter();
        var resolver = new OwnerScopeResolver(settings, RegistryOfQqBotOnly(), filter, Logger);
        await resolver.RefreshAsync();

        Assert.True(filter.IsAllowed(Group(QqBotOwnerBinding.Platform, GroupB)));
    }

    [Fact]
    public async Task Napcat_path_is_unchanged_and_platforms_do_not_pollute_each_other()
    {
        var settings = new MemorySettings();

        // 两个平台各有自己的主人：qq 是 QQ 号，qqbot 是 openid
        await settings.SetAsync(AccessKeys.Owner(AccessKeys.DefaultPlatform), "10001");
        await settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), OwnerOpenId);
        await settings.SetAsync(AccessKeys.ScopeGroups(QqBotOwnerBinding.Platform), GroupA);

        // 黑名单配上：qq 侧的老用例正是"主人在 g10 但那群被拉黑了"，这里原样保留
        var filter = new ChatFilter(
            new ChatFilterOptions { Blacklist = ["qq:g10"] },
            AccessKeys.DefaultPlatform);
        var registry = new ContactDirectoryRegistry(new Dictionary<string, IContactDirectory>
        {
            [AccessKeys.DefaultPlatform] = new NapCatDirectory(),
            [QqBotOwnerBinding.Platform] = new QqBotDirectory(),
        });

        var resolver = new OwnerScopeResolver(settings, registry, filter, Logger);
        await resolver.RefreshAsync();

        var qqAllow = filter.AlwaysAllow(AccessKeys.DefaultPlatform);

        // ⑥ 回归：qq 仍然是"扫群列表 + 群成员"，主人在 g11 不在 g10
        Assert.Contains("qq:p10001", qqAllow);
        Assert.Contains("qq:g11", qqAllow);
        Assert.DoesNotContain("qq:g10", qqAllow);

        // 两个平台互不污染：qq 的放行集合里没有半个 qqbot 会话，反之亦然
        Assert.DoesNotContain(qqAllow, session => session.StartsWith("qqbot:", StringComparison.Ordinal));

        var qqBotAllow = filter.AlwaysAllow(QqBotOwnerBinding.Platform);
        Assert.DoesNotContain(qqBotAllow, session => session.StartsWith("qq:", StringComparison.Ordinal));
        Assert.Contains($"qqbot:g{GroupA}", qqBotAllow);

        // 过滤器本身也按平台判定（qq 的名单不会替 qqbot 做决定）
        Assert.True(filter.IsAllowed(Group("qq", "11")));
        Assert.False(filter.IsAllowed(Group("qq", "10")));
    }

    // ─────────────────────────── 帮手 ───────────────────────────

    private static ChatRef Group(string platform, string id) =>
        new() { Platform = platform, Type = ChatType.Group, Id = id };

    private static IContactDirectoryRegistry RegistryOfQqBotOnly() =>
        new ContactDirectoryRegistry(new Dictionary<string, IContactDirectory>
        {
            [QqBotOwnerBinding.Platform] = new QqBotDirectory(),
        });

    private sealed class MemorySettings : IRuntimeSettingsStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        private readonly object _gate = new();

        public Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            lock (_gate)
            {
                return Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);
            }
        }

        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _values[key] = value;
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>官方平台的真实脾气：好友 / 群 / 群成员都没有（B0 §3.5）。</summary>
    private sealed class QqBotDirectory : IContactDirectory
    {
        public int GroupScanAttempts { get; private set; }

        public Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("官方平台无好友列表接口");

        public Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default)
        {
            GroupScanAttempts++;
            throw new NotSupportedException("官方平台无群列表接口");
        }

        public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
            string groupId, CancellationToken ct = default)
        {
            GroupScanAttempts++;
            throw new NotSupportedException("官方平台无群成员列表接口");
        }

        public Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default) =>
            Task.FromResult<GroupInfo?>(null);

        public Task SetSignatureAsync(string text, CancellationToken ct = default) => Task.CompletedTask;

        public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<JsonNode?> InvokeApiAsync(
            string action, JsonObject? parameters, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(null);
    }

    /// <summary>NapCat 侧的目录：两个群，主人在 g11、不在 g10。</summary>
    private sealed class NapCatDirectory : IContactDirectory
    {
        public Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ContactInfo>>([new ContactInfo("10001", "主人", null)]);

        public Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GroupInfo>>(
            [
                new GroupInfo("10", "主人不在的群", 3, 200),
                new GroupInfo("11", "主人在的群", 3, 200),
            ]);

        public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
            string groupId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GroupMemberInfo>>(
                groupId == "11"
                    ? [new GroupMemberInfo("10001", "主人", null, "member", null)]
                    : [new GroupMemberInfo("20002", "别人", null, "member", null)]);

        public Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default) =>
            Task.FromResult<GroupInfo?>(null);

        public Task SetSignatureAsync(string text, CancellationToken ct = default) => Task.CompletedTask;

        public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<JsonNode?> InvokeApiAsync(
            string action, JsonObject? parameters, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(null);
    }
}
