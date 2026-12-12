using System.Text.Json;
using Serilog;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Api;
using ZipperAIQQ.Server.Api.Handlers;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Server.Identity;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// QQ 官方平台的三个 action（B3）：<c>getQqBotStatus</c> / <c>bindQqBotOwner</c> / <c>setQqBotScope</c>。
/// </summary>
/// <remarks>
/// action 返回匿名对象，所以断言方式统一为"序列化成 <see cref="JsonElement"/> 再按属性名取值"——
/// 不为测试改产品代码，也不依赖内部类型。
/// </remarks>
public sealed class QqBotActionsTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private const string OwnerOpenId = "3F739E1F2C733620681C1483CFBC9B04";
    private const string GroupA = "11112222333344445555666677778888";

    [Fact]
    public async Task Status_exposes_pending_claim_code_and_masks_the_owner()
    {
        var h = new Harness();

        await h.Binding.RecordFirstSenderAsync(
            Sender(OwnerOpenId, "拉链"),
            new ChatRef { Platform = QqBotOwnerBinding.Platform, Type = ChatType.Private, Id = OwnerOpenId });

        var json = await RunAsync(h.NewStatus(channelConnected: true), "{}");

        Assert.Equal(QqBotOwnerBinding.Platform, json.GetProperty("platform").GetString());
        Assert.True(json.GetProperty("available").GetBoolean());
        Assert.True(json.GetProperty("connected").GetBoolean());
        Assert.True(json.GetProperty("configured").GetBoolean());

        // appId 打码（半截足够辨认，不必把凭据的一部分散出去）
        Assert.Equal("1020…4567", json.GetProperty("appId").GetString());

        // 待认领 openid **明文**：客户端要拿它去调 bindQqBotOwner，打码就绑不了
        var pending = json.GetProperty("pendingClaim");
        Assert.Equal(OwnerOpenId, pending.GetProperty("openId").GetString());
        Assert.Equal("拉链", pending.GetProperty("nickname").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("claimCode").GetString()));

        // 当前主人：没绑就是 null，绑了也只给打码值
        Assert.False(json.GetProperty("owner").GetProperty("bound").GetBoolean());
    }

    [Fact]
    public async Task Status_reports_unavailable_channel_when_official_driver_is_off()
    {
        var h = new Harness();
        var json = await RunAsync(
            h.NewStatus(channelConnected: false, official: false, withChannel: false),
            "{}");

        // "没接入"与"断线"是两件事：official=false + available=false，客户端提示完全不同
        Assert.False(json.GetProperty("official").GetBoolean());
        Assert.False(json.GetProperty("available").GetBoolean());
        Assert.False(json.GetProperty("connected").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("pendingClaim").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("claimCode").ValueKind);
    }

    [Fact]
    public async Task Bind_action_writes_owner_on_correct_code()
    {
        var h = new Harness();
        await h.Binding.RecordFirstSenderAsync(
            Sender(OwnerOpenId, "拉链"),
            new ChatRef { Platform = QqBotOwnerBinding.Platform, Type = ChatType.Private, Id = OwnerOpenId });

        var code = (await h.Binding.EnsureClaimCodeAsync()).ClaimCode!;
        var json = await RunAsync(
            h.NewBind(),
            $$"""
            { "openid": "{{OwnerOpenId}}", "code": "{{code}}" }
            """);

        Assert.True(json.GetProperty("bound").GetBoolean());
        Assert.Equal("immediate", json.GetProperty("effective").GetString());
        Assert.Equal(OwnerOpenId, await AccessSettings.GetOwnerAsync(h.Settings, QqBotOwnerBinding.Platform));
    }

    [Fact]
    public async Task Bind_action_maps_already_bound_to_conflict()
    {
        var h = new Harness();
        await h.Settings.SetAsync(AccessKeys.Owner(QqBotOwnerBinding.Platform), OwnerOpenId);

        var ex = await Assert.ThrowsAsync<ApiException>(() => RunAsync(
            h.NewBind(),
            $$"""
            { "openid": "{{OwnerOpenId}}", "code": "ABCDEFGH" }
            """));

        // 409：这是"状态冲突，得先做别的动作"，不是参数写错（400）
        Assert.Equal(ApiResponse.Conflict, ex.Code);
        Assert.Contains("已有主人", ex.Message);
    }

    [Fact]
    public async Task Bind_action_requires_both_fields()
    {
        var h = new Harness();

        var ex = await Assert.ThrowsAsync<ApiException>(
            () => RunAsync(h.NewBind(), """{ "openid": "X" }"""));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
    }

    [Fact]
    public async Task Set_scope_writes_key_and_takes_effect_immediately()
    {
        var h = new Harness();

        var json = await RunAsync(h.NewScope(), $$"""
            { "groupOpenIds": ["{{GroupA}}"] }
            """);

        Assert.Equal(1, json.GetProperty("count").GetInt32());
        Assert.Equal(
            GroupA,
            await h.Settings.GetAsync(AccessKeys.ScopeGroups(QqBotOwnerBinding.Platform)));

        // 主人放行范围立即重算（不等 10 分钟轮询）
        Assert.True(h.OwnerScope.RefreshCount > 0);
    }

    [Fact]
    public async Task Set_scope_accepts_empty_array_as_clear()
    {
        var h = new Harness();
        await h.Settings.SetAsync(AccessKeys.ScopeGroups(QqBotOwnerBinding.Platform), GroupA);

        var json = await RunAsync(h.NewScope(), """{ "groupOpenIds": [] }""");

        // 空数组是**合法输入**（清空 = 只放行主人私聊），不是坏 payload
        Assert.Equal(0, json.GetProperty("count").GetInt32());
        Assert.Equal(
            string.Empty,
            await h.Settings.GetAsync(AccessKeys.ScopeGroups(QqBotOwnerBinding.Platform)));
    }

    [Fact]
    public async Task Set_scope_rejects_missing_field()
    {
        var h = new Harness();

        var ex = await Assert.ThrowsAsync<ApiException>(
            () => RunAsync(h.NewScope(), "{}"));

        // 分不清"我要清空"和"我忘了传" → 必须报错，而不是默默清空
        Assert.Equal(ApiResponse.BadRequest, ex.Code);
        Assert.Contains("groupOpenIds", ex.Message);
    }

    // ─────────────────────────── 帮手 ───────────────────────────

    private static async Task<JsonElement> RunAsync(IApiAction action, string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var data = await action.HandleAsync(doc.RootElement, CancellationToken.None);
        return JsonSerializer.SerializeToElement(data, WebJson);
    }

    private static SenderInfo Sender(string userId, string? nickname) =>
        new() { UserId = userId, Nickname = nickname };

    private sealed class Harness
    {
        public MemorySettings Settings { get; } = new();

        public FakeConfigs Configs { get; } = new();

        public FakeOwnerScope OwnerScope { get; } = new();

        public ConfiguredRoleResolver Roles { get; } = new([], [], AccessKeys.DefaultPlatform);

        public QqBotOwnerBinding Binding { get; }

        public Harness()
        {
            Binding = new QqBotOwnerBinding(
                Settings,
                new OwnerService(Settings, Roles, OwnerScope, Configs),
                Logger);
        }

        public GetQqBotStatusAction NewStatus(
            bool channelConnected, bool official = true, bool withChannel = true)
        {
            var options = new ServerOptions
            {
                // 必填项只是为了让 ServerOptions 能构造（本类不碰它们）
                NapCatWebSocketUrl = "ws://127.0.0.1:1",
                LlmApiKey = "test",
                LlmBaseUrl = "https://api.example",
                LlmModel = "deepseek-chat",
                QqDriver = official
                    ? ZipperAIQQ.Channel.QqBot.QqDriver.Official
                    : ZipperAIQQ.Channel.QqBot.QqDriver.NapCat,
                QqBot = new ZipperAIQQ.Channel.QqBot.QqBotOptions
                {
                    AppId = "10201234567",
                    AppSecret = "not-a-real-secret",
                },
            };

            IEnumerable<IRecoverableChannel> channels = withChannel
                ? [new FakeChannel { IsConnected = channelConnected }]
                : [];

            return new GetQqBotStatusAction(Settings, Binding, options, new ChatFilter(), channels);
        }

        public BindQqBotOwnerAction NewBind() => new(Binding);

        public SetQqBotScopeAction NewScope() => new(Settings, OwnerScope, Configs);
    }

    /// <summary>官方通道的假实现：只关心"连没连"。</summary>
    private sealed class FakeChannel : IRecoverableChannel
    {
        public string Platform => QqBotOwnerBinding.Platform;

        public bool IsConnected { get; init; }

        public Task<bool> TryRecoverAsync(CancellationToken ct) => Task.FromResult(IsConnected);
    }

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

    private sealed class FakeConfigs : IConfigStore
    {
        public List<string> Audits { get; } = [];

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
            Audits.Add(action);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>([]);
    }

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
