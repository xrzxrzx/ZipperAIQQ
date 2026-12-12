using Serilog;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// 主人放行范围：黑名单优先（D75）。
/// </summary>
/// <remarks>
/// 实际 bug：主人所在的群被拉黑后，仍因为「主人放行」收到回复。
/// 解析器现在不再把被拉黑的群写进 <c>AlwaysAllow</c>，过滤器本身也把黑名单排在最前。
/// <para>
/// B6（NapCat 下线）之后 <c>qq</c> 不再参与遍历，所以这条用例的平台换成**抖音**
/// （它才是今天走"扫群列表 + 群成员"那条路的平台），断言口径一个字没改。
/// </para>
/// </remarks>
public sealed class OwnerScopeResolverTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    [Fact]
    public async Task Blacklisted_groups_are_not_added_to_owner_scope()
    {
        var Platform = AccessKeys.DouyinPlatform;

        var settings = new MemorySettings();
        await settings.SetAsync(AccessKeys.Owner(Platform), "10001");

        // 构造时要显式给平台：ChatFilter 的榜单按平台分桶，不给就落在 legacy 的 qq 桶里
        // （那时黑名单压根不作用在抖音上，用例会"通过"得毫无意义）
        var filter = new ChatFilter(new ChatFilterOptions { Blacklist = [$"{Platform}:g10"] }, Platform);
        var registry = new ContactDirectoryRegistry(new Dictionary<string, IContactDirectory>
        {
            [Platform] = new FakeDirectory(),
        });

        var resolver = new OwnerScopeResolver(settings, registry, filter, Logger);
        await resolver.RefreshAsync();

        Assert.Contains($"{Platform}:p10001", filter.AlwaysAllow(Platform));
        Assert.DoesNotContain($"{Platform}:g10", filter.AlwaysAllow(Platform));
        Assert.Contains($"{Platform}:g11", filter.AlwaysAllow(Platform));

        Assert.False(filter.IsAllowed(new ChatRef { Platform = Platform, Type = ChatType.Group, Id = "10" }));
        Assert.True(filter.IsAllowed(new ChatRef { Platform = Platform, Type = ChatType.Group, Id = "11" }));
    }

    /// <summary>
    /// 历史 <c>qq</c>（NapCat）平台**不再参与遍历**：即便有人把它的目录塞进注册表。
    /// </summary>
    /// <remarks>
    /// B6 之后 QQ 只有 qqbot 一条通道，<c>qq</c> 仅是库里历史数据的平台标识。
    /// 若还去扫它的群，每轮都会对着一个不存在的通道抛 <c>ChannelUnavailable</c>，
    /// 把整轮刷新拖进 60 秒重试分支（10 分钟节奏的日志再也轮不到）。
    /// </remarks>
    [Fact]
    public async Task Retired_qq_platform_is_not_traversed()
    {
        var settings = new MemorySettings();
        await settings.SetAsync(AccessKeys.Owner(AccessKeys.DefaultPlatform), "10001");

        var filter = new ChatFilter(new ChatFilterOptions());
        var registry = new ContactDirectoryRegistry(new Dictionary<string, IContactDirectory>
        {
            [AccessKeys.DefaultPlatform] = new ThrowingDirectory(),
        });

        var resolver = new OwnerScopeResolver(settings, registry, filter, Logger);
        await resolver.RefreshAsync();

        // 一条都没算：不扫群（那会抛），也不给 qq 放行任何会话
        Assert.Empty(filter.AlwaysAllow(AccessKeys.DefaultPlatform));
        Assert.Empty(resolver.Current);
    }

    private sealed class MemorySettings : IRuntimeSettingsStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);

        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }
    }

    /// <summary>两个群：g10（主人在，但被拉黑）与 g11（主人在，正常）。</summary>
    private sealed class FakeDirectory : IContactDirectory
    {
        public Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ContactInfo>>([]);

        public Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GroupInfo>>(
            [
                new GroupInfo("10", "拉黑群", 2, 200),
                new GroupInfo("11", "正常群", 2, 200),
            ]);

        public Task SetSignatureAsync(string text, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default) =>
            Task.FromResult<GroupInfo?>(null);

        public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
            string groupId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GroupMemberInfo>>(
                [new GroupMemberInfo("10001", "主人", null, "member", null)]);

        public Task<System.Text.Json.Nodes.JsonNode?> InvokeApiAsync(
            string action,
            System.Text.Json.Nodes.JsonObject? parameters,
            CancellationToken ct = default) =>
            Task.FromResult<System.Text.Json.Nodes.JsonNode?>(null);
    }

    /// <summary>不该被碰的目录：任何查询都抛「通道不可用」，被调用即说明遍历没跳过它。</summary>
    private sealed class ThrowingDirectory : IContactDirectory
    {
        public Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default) =>
            throw new ChannelUnavailableException(AccessKeys.DefaultPlatform, "NapCat 通道已归档（B6）");

        public Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default) =>
            throw new ChannelUnavailableException(AccessKeys.DefaultPlatform, "NapCat 通道已归档（B6）");

        public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
            string groupId, CancellationToken ct = default) =>
            throw new ChannelUnavailableException(AccessKeys.DefaultPlatform, "NapCat 通道已归档（B6）");

        public Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default) =>
            throw new ChannelUnavailableException(AccessKeys.DefaultPlatform, "NapCat 通道已归档（B6）");

        public Task SetSignatureAsync(string text, CancellationToken ct = default) => Task.CompletedTask;

        public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<System.Text.Json.Nodes.JsonNode?> InvokeApiAsync(
            string action,
            System.Text.Json.Nodes.JsonObject? parameters,
            CancellationToken ct = default) =>
            Task.FromResult<System.Text.Json.Nodes.JsonNode?>(null);
    }
}
