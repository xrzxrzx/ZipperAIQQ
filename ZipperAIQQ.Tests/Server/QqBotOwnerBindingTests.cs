using Serilog;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Server.Identity;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// QQ 官方平台的主认领状态机（B3 / G3 / Q-3）。
/// </summary>
/// <remarks>
/// <para>
/// 这一层的每一条用例都对应方案里的一条验收：
/// ① 只认第一个 ② 口令错拒绝 ③ 已有主人拒绝覆盖 ④ 成功后 <c>access.qqbot.owner</c> 生效 + 待认领清空。
/// </para>
/// <para>
/// 全部用**假存储 + 假目录**，不打任何网络：认领是纯状态机，验的是"哪些写、哪些不写"，
/// 掺进真实依赖只会把要验的东西盖住。
/// </para>
/// </remarks>
public sealed class QqBotOwnerBindingTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    /// <summary>常量拼出来的 openid 形态（32 位大写十六进制）与真实平台一致。</summary>
    private const string AliceOpenId = "3F739E1F2C733620681C1483CFBC9B04";
    private const string BobOpenId = "AABBCCDDEEFF00112233445566778899";

    [Fact]
    public async Task First_private_sender_is_recorded_and_later_senders_are_ignored()
    {
        var harness = new Harness();

        await harness.Binding.RecordFirstSenderAsync(Sender(AliceOpenId), Private(AliceOpenId));
        await harness.Binding.RecordFirstSenderAsync(Sender(BobOpenId, "后来的人"), Private(BobOpenId));

        var state = await harness.Binding.GetStateAsync();

        // ① 只认第一个：第二次发私聊的人一个字都没写进去
        Assert.True(state.HasPendingClaim);
        Assert.Equal(AliceOpenId, state.OpenId);
        Assert.Equal(AliceOpenId, harness.Settings.Value(QqBotOwnerBinding.ClaimOpenIdKey));

        // 昵称没给就是空串（写入时机固定，不给"有时少一行"留缝）
        Assert.Equal(string.Empty, harness.Settings.Value(QqBotOwnerBinding.ClaimNicknameKey));

        // 认领记录自带一个一次性口令（Q-3：客户端可见、服务端生成）
        Assert.False(string.IsNullOrWhiteSpace(state.ClaimCode));
        Assert.Equal(QqBotOwnerBinding.ClaimCodeLength, state.ClaimCode!.Length);
    }

    [Fact]
    public async Task Group_messages_and_other_platforms_never_create_a_claim()
    {
        var harness = new Harness();

        // 群里先说一句：不算（群 member_openid 与私聊 openid 不是同一份语义，
        // 而且谁先在群里说话的概率远高于主人先来私聊 —— 认了它等于白送抢绑入口）
        await harness.Binding.RecordFirstSenderAsync(
            Sender(BobOpenId),
            new ChatRef { Platform = QqBotOwnerBinding.Platform, Type = ChatType.Group, Id = "G1" });

        // NapCat 的 qq 平台更不该写 qqbot 的认领记录（平台隔离）
        await harness.Binding.RecordFirstSenderAsync(
            Sender("10001"),
            new ChatRef { Platform = AccessKeys.DefaultPlatform, Type = ChatType.Private, Id = "10001" });

        var state = await harness.Binding.GetStateAsync();

        Assert.False(state.HasPendingClaim);
        Assert.Null(harness.Settings.Value(QqBotOwnerBinding.ClaimOpenIdKey));
    }

    [Fact]
    public async Task Claim_code_is_stable_across_reads()
    {
        var harness = new Harness();

        await harness.Binding.RecordFirstSenderAsync(Sender(AliceOpenId), Private(AliceOpenId));
        var first = await harness.Binding.EnsureClaimCodeAsync();
        var second = await harness.Binding.EnsureClaimCodeAsync();

        // 口令是"抄一次"的东西：每次查状态都换一个，等于谁都抄不对
        Assert.Equal(first.ClaimCode, second.ClaimCode);
    }

    [Fact]
    public async Task Wrong_code_is_rejected_and_owner_stays_unbound()
    {
        var harness = new Harness();

        await harness.Binding.RecordFirstSenderAsync(Sender(AliceOpenId), Private(AliceOpenId));
        var state = await harness.Binding.EnsureClaimCodeAsync();
        var wrong = state.ClaimCode == "ABCDEFGH" ? "ABCDEFGJ" : "ABCDEFGH";

        var result = await harness.Binding.BindAsync(AliceOpenId, wrong);

        // ② 口令错：拒绝，且**什么都没写**
        Assert.False(result.Ok);
        Assert.Equal(QqBotBindOutcome.CodeMismatch, result.Outcome);
        Assert.Null(await AccessSettings.GetOwnerAsync(harness.Settings, QqBotOwnerBinding.Platform));
        Assert.Equal(AliceOpenId, harness.Settings.Value(QqBotOwnerBinding.ClaimOpenIdKey));
    }

    [Fact]
    public async Task Mismatched_openid_is_rejected()
    {
        var harness = new Harness();

        await harness.Binding.RecordFirstSenderAsync(Sender(AliceOpenId), Private(AliceOpenId));
        var state = await harness.Binding.EnsureClaimCodeAsync();

        // 拿着口令去绑**另一个** openid：等同于"帮别人认领"，必须拒
        var result = await harness.Binding.BindAsync(BobOpenId, state.ClaimCode!);

        Assert.False(result.Ok);
        Assert.Equal(QqBotBindOutcome.OpenIdMismatch, result.Outcome);
        Assert.Null(await AccessSettings.GetOwnerAsync(harness.Settings, QqBotOwnerBinding.Platform));
    }

    [Fact]
    public async Task Successful_bind_writes_owner_and_clears_the_claim()
    {
        var harness = new Harness();

        await harness.Binding.RecordFirstSenderAsync(Sender(AliceOpenId, "拉链"), Private(AliceOpenId));
        var state = await harness.Binding.EnsureClaimCodeAsync();

        var result = await harness.Binding.BindAsync(AliceOpenId, state.ClaimCode!);

        Assert.True(result.Ok);
        Assert.Equal(QqBotBindOutcome.Bound, result.Outcome);

        // ④ access.qqbot.owner 生效（走 OwnerService：写库 + 昵称 + 立即生效 + 审计）
        Assert.Equal(AliceOpenId, await AccessSettings.GetOwnerAsync(harness.Settings, QqBotOwnerBinding.Platform));
        Assert.Equal("拉链", await AccessSettings.GetOwnerNameAsync(harness.Settings, QqBotOwnerBinding.Platform));

        // 权限解析器立即认得他（不用重启）
        Assert.Equal(Role.Owner, harness.Roles.Resolve(AliceOpenId, QqBotOwnerBinding.Platform));

        // 旧键（NapCat 时代）不动：回切 qq 时原主人不能凭空消失（A-14）
        Assert.Null(harness.Settings.Value(AccessKeys.LegacyOwnerKey));

        // ④ 待认领与口令一起清空（一次性；存储层没有 delete，"清空"= 写成空串）
        Assert.False((await harness.Binding.GetStateAsync()).HasPendingClaim);
        Assert.Equal(string.Empty, harness.Settings.Value(QqBotOwnerBinding.ClaimOpenIdKey));
        Assert.Equal(string.Empty, harness.Settings.Value(QqBotOwnerBinding.ClaimCodeKey));

        // 主人放行范围被触发重算（私聊 + 放行清单）
        Assert.True(harness.OwnerScope.RefreshCount > 0);
    }

    [Fact]
    public async Task Existing_owner_refuses_rebinding_even_with_a_valid_code()
    {
        var harness = new Harness();
        await harness.Settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), AliceOpenId);

        // 已经有主人了：这时不该再记录待认领
        await harness.Binding.RecordFirstSenderAsync(Sender(BobOpenId), Private(BobOpenId));
        Assert.False((await harness.Binding.GetStateAsync()).HasPendingClaim);

        // 硬塞一个口令也绑不了（口令为空 → 与"待认领记录不存在"冲突，必须先有记录）
        var result = await harness.Binding.BindAsync(BobOpenId, "ABCDEFGH");

        // ③ 已有主人：拒绝覆盖，且原因是可读的（不是 500 也不是静默成功）
        Assert.False(result.Ok);
        Assert.Equal(QqBotBindOutcome.AlreadyBound, result.Outcome);
        Assert.Contains("已有主人", result.Reason);

        // 原主人一个字节都没变
        Assert.Equal(AliceOpenId, await AccessSettings.GetOwnerAsync(harness.Settings, QqBotOwnerBinding.Platform));
    }

    [Fact]
    public async Task Bind_without_pending_claim_reports_readable_reason()
    {
        var harness = new Harness();

        var result = await harness.Binding.BindAsync(AliceOpenId, "ABCDEFGH");

        Assert.False(result.Ok);
        Assert.Equal(QqBotBindOutcome.NoPendingClaim, result.Outcome);
        Assert.Contains("没有待认领记录", result.Reason);
    }

    [Fact]
    public void Mask_keeps_only_the_edges()
    {
        Assert.Equal("3F73…9B04", QqBotOwnerBinding.Mask(AliceOpenId));
        Assert.Equal("****", QqBotOwnerBinding.Mask("12345678"));
        Assert.Null(QqBotOwnerBinding.Mask(null));
        Assert.Null(QqBotOwnerBinding.Mask("   "));
    }

    // ─────────────────────────── 帮手 ───────────────────────────

    private static SenderInfo Sender(string userId, string? nickname = null) =>
        new() { UserId = userId, Nickname = nickname };

    private static ChatRef Private(string userId) =>
        new() { Platform = QqBotOwnerBinding.Platform, Type = ChatType.Private, Id = userId };

    private sealed class Harness
    {
        public MemorySettings Settings { get; } = new();

        public FakeConfigs Configs { get; } = new();

        public ConfiguredRoleResolver Roles { get; } =
            new([], [], AccessKeys.DefaultPlatform);

        public FakeOwnerScope OwnerScope { get; } = new();

        public QqBotOwnerBinding Binding { get; }

        public Harness()
        {
            var owners = new OwnerService(Settings, Roles, OwnerScope, Configs);
            Binding = new QqBotOwnerBinding(Settings, owners, Logger);
        }
    }

    /// <summary>内存 KV（线程安全：状态机的门只保护自己，不该由测试的假实现背锅）。</summary>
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

        public string? Value(string key)
        {
            lock (_gate)
            {
                return _values.TryGetValue(key, out var value) ? value : null;
            }
        }
    }

    /// <summary>配置库的假实现：只需要接住审计。</summary>
    private sealed class FakeConfigs : IConfigStore
    {
        public List<(string Action, string Actor, string? Target)> Audits { get; } = [];

        public Task<IReadOnlyList<ModelEndpointSetting>> ListEndpointsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ModelEndpointSetting>>([]);

        public Task<ModelEndpointSetting?> GetEndpointAsync(string name, CancellationToken ct = default) =>
            Task.FromResult<ModelEndpointSetting?>(null);

        public Task UpsertEndpointAsync(ModelEndpointSetting endpoint, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task DeleteEndpointAsync(string name, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<RoleBinding>> ListRolesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RoleBinding>>([]);

        public Task SetRoleAsync(string role, string endpointName, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task AppendAuditAsync(string action, string actor, string? target, CancellationToken ct = default)
        {
            Audits.Add((action, actor, target));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>([]);
    }

    /// <summary>主人放行范围：绑定后应被触发一次刷新（测试不需要真去解析群）。</summary>
    private sealed class FakeOwnerScope : IOwnerScope
    {
        public int RefreshCount { get; private set; }

        public IReadOnlyCollection<string> Current => [];

        public Task RefreshAsync(CancellationToken ct = default)
        {
            RefreshCount++;
            return Task.CompletedTask;
        }
    }
}
