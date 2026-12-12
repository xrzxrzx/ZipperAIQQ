using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using ZipperAIQQ.Channel.QqBot;
using ZipperAIQQ.Server.Api;
using ZipperAIQQ.Server.Api.Handlers;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// <c>setQqBotConfig</c>（B8，2026-12-13）：客户端配 AppID / AppSecret，AppSecret **加密落库**。
/// </summary>
/// <remarks>
/// <para>
/// 四条必须钉住的纪律（方案 §6.1 + AGENTS.md §七）：
/// </para>
/// <list type="number">
///   <item><b>明文不落库</b>：库里那一行必须与明文**不相等**（而且要等于 protector 的输出）；</item>
///   <item><b>空 = 不改</b>：只传 appId 时旧 secret 密文原样保留（轮换 secret 不该要求重打 AppID）；</item>
///   <item><b>什么都没有就 400</b>：空 appId 且库里 / 环境变量都没有值 → 可读中文原因，而不是写进一个空壳；</item>
///   <item><b>永不回显 secret</b>：响应序列化出来的字符串里不许出现明文，也不许出现密文。</item>
/// </list>
/// <para>
/// 断言方式统一"序列化成 JSON 再按属性名取值"：action 返回匿名对象，不为测试改产品代码。
/// </para>
/// </remarks>
public sealed class SetQqBotConfigActionTests
{
    private const string AppId = "10201234567";
    private const string Secret = "plain-app-secret-must-never-be-stored";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task 存了appId和secret时secret只以密文落库且响应不含明文()
    {
        var h = new Harness();

        var json = await RunAsync(h.NewAction(), $$"""
            { "appId": "{{AppId}}", "appSecret": "{{Secret}}" }
            """);

        // 出参形状（方案 §6.1）：appId 明文回显 / hasSecret / effective=restart
        Assert.Equal(AppId, json.GetProperty("appId").GetString());
        Assert.True(json.GetProperty("hasSecret").GetBoolean());
        Assert.Equal("restart", json.GetProperty("effective").GetString());

        // appId 明文存（它是机器人的公开身份，不是密钥）
        Assert.Equal(AppId, await h.Settings.GetAsync(QqBotCredentials.AppIdKey));

        // secret **必须**是密文：读原始值断言不等于明文，且形状就是 protector 的输出
        var stored = await h.Settings.GetAsync(QqBotCredentials.AppSecretCipherKey);
        Assert.NotNull(stored);
        Assert.NotEqual(Secret, stored);
        Assert.Equal(h.Protector.Encrypt(Secret), stored);

        // 响应里既没有明文也没有密文（回显口径与 LLM key / 抖音 token 一致）
        var raw = json.GetRawText();
        Assert.DoesNotContain(Secret, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(stored!, raw, StringComparison.Ordinal);

        // 审计记了"改了 secret"，但没记值
        Assert.Contains(h.Configs.Audits, a => a.StartsWith("setQqBotConfig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 只传appId时旧secret密文原样保留()
    {
        var h = new Harness();
        await RunAsync(h.NewAction(), $$"""
            { "appId": "{{AppId}}", "appSecret": "{{Secret}}" }
            """);

        var cipherBefore = await h.Settings.GetAsync(QqBotCredentials.AppSecretCipherKey);

        var json = await RunAsync(h.NewAction(), """{ "appId": "10209999999" }""");

        Assert.Equal("10209999999", json.GetProperty("appId").GetString());
        Assert.True(json.GetProperty("hasSecret").GetBoolean());

        // 「空 = 不清空」：密文一个字节都不该动
        Assert.Equal(cipherBefore, await h.Settings.GetAsync(QqBotCredentials.AppSecretCipherKey));
        Assert.Equal("10209999999", await h.Settings.GetAsync(QqBotCredentials.AppIdKey));

        // 反过来：只传 secret 时 AppID 也不动
        await RunAsync(h.NewAction(), """{ "appSecret": "rotated-secret" }""");
        Assert.Equal("10209999999", await h.Settings.GetAsync(QqBotCredentials.AppIdKey));
        Assert.Equal(
            h.Protector.Encrypt("rotated-secret"),
            await h.Settings.GetAsync(QqBotCredentials.AppSecretCipherKey));
    }

    [Fact]
    public async Task appId为空且没有任何已有值时返回400()
    {
        // 库里没有 AppID，options 里也没有（既不来自环境变量也不来自 YAML）
        var h = new Harness();

        var ex = await Assert.ThrowsAsync<ApiException>(
            () => RunAsync(h.NewAction(), $$"""{ "appSecret": "{{Secret}}" }"""));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
        Assert.Contains("appId", ex.Message, StringComparison.OrdinalIgnoreCase);

        // 400 就是"什么都没写"：别留下半个配置
        Assert.Null(await h.Settings.GetAsync(QqBotCredentials.AppIdKey));
        Assert.Null(await h.Settings.GetAsync(QqBotCredentials.AppSecretCipherKey));
    }

    [Fact]
    public async Task 首次配置缺secret时返回400而不是留个半套配置()
    {
        var h = new Harness();

        var ex = await Assert.ThrowsAsync<ApiException>(
            () => RunAsync(h.NewAction(), $$"""{ "appId": "{{AppId}}" }"""));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
        Assert.Contains("appSecret", ex.Message, StringComparison.OrdinalIgnoreCase);

        // 存了 AppID 却没 secret 的话，重启后照样起不来，而界面会显示"已保存" —— 索性两件一起要
        Assert.Null(await h.Settings.GetAsync(QqBotCredentials.AppIdKey));
    }

    [Fact]
    public async Task 环境变量里已有凭据时只补secret也算配好()
    {
        // 老部署：AppID / AppSecret 都在环境变量（这里用 options 模拟），库里什么都没存
        var h = new Harness(bootstrapAppId: AppId, bootstrapSecret: "env-secret");

        var json = await RunAsync(h.NewAction(), """{ "appSecret": "ui-secret" }""");

        Assert.Equal(AppId, json.GetProperty("appId").GetString());
        Assert.True(json.GetProperty("hasSecret").GetBoolean());

        // AppID 沿用了引导配置、没被写进库（"空 = 不改"）；只有 secret 落了密文
        Assert.Null(await h.Settings.GetAsync(QqBotCredentials.AppIdKey));
        Assert.Equal(
            h.Protector.Encrypt("ui-secret"),
            await h.Settings.GetAsync(QqBotCredentials.AppSecretCipherKey));
    }

    // ─────────────────────────── 帮手 ───────────────────────────

    private static async Task<JsonElement> RunAsync(IApiAction action, string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var data = await action.HandleAsync(doc.RootElement, CancellationToken.None);
        return JsonSerializer.SerializeToElement(data, WebJson);
    }

    private sealed class Harness(string bootstrapAppId = "", string bootstrapSecret = "")
    {
        public MemorySettings Settings { get; } = new();

        public FakeProtector Protector { get; } = new();

        public FakeConfigs Configs { get; } = new();

        public ServerOptions Options { get; } = new()
        {
            NapCatWebSocketUrl = string.Empty,
            LlmApiKey = "test",
            LlmBaseUrl = "https://example.invalid",
            LlmModel = "test-model",
            QqBot = new QqBotOptions { AppId = bootstrapAppId, AppSecret = bootstrapSecret },
        };

        public SetQqBotConfigAction NewAction() =>
            new(Settings, Protector, Configs, Options, QuietLogger.Instance);
    }
}

/// <summary>
/// 启动回读（B8）：库里有凭据 → 覆盖 <see cref="ServerOptions.QqBot"/> 且校验通过。
/// </summary>
/// <remarks>
/// 这条链的坑在于"配了却起不来"：<see cref="ServerOptions.ValidateRequired()"/> 会因为缺
/// AppID / AppSecret 拒绝启动，而库里的值要等建库后才读得到 —— 所以这里用**假 settings + 假 protector**
/// 把"回读之后校验必须通过"直接钉死，不依赖真实库与真实密钥环。
/// </remarks>
public sealed class QqBotCredentialReadbackTests
{
    private const string DbAppId = "10200000001";
    private const string DbSecret = "db-only-secret";

    [Fact]
    public async Task 库里有凭据时覆盖引导配置且校验通过()
    {
        var settings = new MemorySettings();
        var protector = new FakeProtector();
        await settings.SetAsync(QqBotCredentials.AppIdKey, DbAppId);
        await settings.SetAsync(QqBotCredentials.AppSecretCipherKey, protector.Encrypt(DbSecret));

        // 引导配置里空着（这台机器只打算用界面配）
        var options = CreateBase();
        Assert.False(options.QqBot.IsConfigured);

        var merged = await QqBotCredentials.ApplyAsync(options, settings, protector, QuietLogger.Instance);

        Assert.Equal(DbAppId, merged.QqBot.AppId);
        Assert.Equal(DbSecret, merged.QqBot.AppSecret);
        Assert.True(merged.QqBot.IsConfigured);

        // 关键一步：回读之后**完整校验必须过** —— 不然就是"配了却起不来"
        merged.ValidateRequired();
    }

    [Fact]
    public async Task 库里没凭据时沿用环境变量或YAML()
    {
        var options = CreateBase() with
        {
            QqBot = new QqBotOptions { AppId = "env-app", AppSecret = "env-secret" },
        };

        var merged = await QqBotCredentials.ApplyAsync(
            options, new MemorySettings(), new FakeProtector(), QuietLogger.Instance);

        Assert.Equal("env-app", merged.QqBot.AppId);
        Assert.Equal("env-secret", merged.QqBot.AppSecret);
        merged.ValidateRequired();
    }

    [Fact]
    public async Task 库里的值优先于环境变量()
    {
        // 优先级：库（界面配的）> 环境变量 > YAML —— 界面改完却要让位给部署时写的值，等于这个入口没用
        var settings = new MemorySettings();
        var protector = new FakeProtector();
        await settings.SetAsync(QqBotCredentials.AppIdKey, DbAppId);
        await settings.SetAsync(QqBotCredentials.AppSecretCipherKey, protector.Encrypt(DbSecret));

        var options = CreateBase() with
        {
            QqBot = new QqBotOptions { AppId = "env-app", AppSecret = "env-secret" },
        };

        var merged = await QqBotCredentials.ApplyAsync(options, settings, protector, QuietLogger.Instance);

        Assert.Equal(DbAppId, merged.QqBot.AppId);
        Assert.Equal(DbSecret, merged.QqBot.AppSecret);
    }

    [Fact]
    public async Task 密文解不开时回退环境变量并告警而不是起不来()
    {
        var settings = new MemorySettings();
        await settings.SetAsync(QqBotCredentials.AppSecretCipherKey, "garbage-cipher");

        var options = CreateBase() with
        {
            QqBot = new QqBotOptions { AppId = "env-app", AppSecret = "env-secret" },
        };

        var merged = await QqBotCredentials.ApplyAsync(
            options, settings, new FakeProtector(), QuietLogger.Instance);

        // 主密钥被换过 = 解不开是事实，不是故障；沿用引导配置至少还能跑
        Assert.Equal("env-secret", merged.QqBot.AppSecret);
        merged.ValidateRequired();
    }

    [Theory]
    [InlineData(null, null, QqBotCredentials.SourceNone)]
    [InlineData("", "", QqBotCredentials.SourceNone)]
    [InlineData(null, "env-secret", QqBotCredentials.SourceEnvironment)]
    [InlineData("cipher", null, QqBotCredentials.SourceDatabase)]
    [InlineData("cipher", "env-secret", QqBotCredentials.SourceDatabase)]
    public void 来源判定只看有没有密文与引导值(string? cipher, string? bootstrap, string expected)
        => Assert.Equal(expected, QqBotCredentials.SecretSource(cipher, bootstrap));

    private static ServerOptions CreateBase() => new()
    {
        NapCatWebSocketUrl = string.Empty,
        LlmApiKey = "test",
        LlmBaseUrl = "https://example.invalid",
        LlmModel = "test-model",
    };
}

/// <summary>
/// 真 Data Protection 的一轮加解密（B8）：验"回读用的解密器"与"启动后的加密器"是同一套口径。
/// </summary>
/// <remarks>
/// <para>
/// 这条用例守的是一个**只看代码看不出来的坑**：<c>Program.cs</c> 里的回读发生在
/// <c>AddDataProtection()</c> **之前**（凭据要赶在装配通道之前灌进 <see cref="ServerOptions"/>），
/// 所以那里手工 <c>DataProtectionProvider.Create(密钥环目录, SetApplicationName)</c> 建了一个
/// 只用来解密的 provider。**密钥环目录或应用名只要有一处与启动后那段不一致，解出来就永远是 null** ——
/// 表现是"库里明明配了 AppSecret，重启后照样说没配"，而日志里只有一句"解不开"。
/// </para>
/// <para>
/// 这里用两个**独立的** provider 实例模拟"回读时那个"与"启动后那个"：同一个目录、同一个应用名，
/// 一边加密一边解密必须通；应用名不一致时必须解不开（后者证明这层隔离真的在起作用）。
/// </para>
/// </remarks>
public sealed class QqBotSecretProtectorRoundTripTests : IDisposable
{
    private readonly string _keysDirectory =
        Path.Combine(Path.GetTempPath(), $"zipper-dp-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_keysDirectory))
            {
                Directory.Delete(_keysDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录删不掉不影响测试结论
        }
    }

    [Fact]
    public void 同一个密钥环与同一个应用名可以跨provider解密()
    {
        var cipher = CreateProtector("ZipperAIQQ").Protect("db-secret-value");

        // 另一个实例 = 重启后那个 provider
        var readSide = CreateProtector("ZipperAIQQ");

        Assert.Equal("db-secret-value", readSide.Unprotect(cipher));
        Assert.DoesNotContain("db-secret-value", cipher, StringComparison.Ordinal);
    }

    [Fact]
    public void 应用名不一致时解不开且不抛()
    {
        var cipher = CreateProtector("ZipperAIQQ").Protect("db-secret-value");

        // 应用名是 Data Protection 的用途隔离之一：写错就解不开（这里刻意用错的那个）
        var other = CreateProtector("SomeOtherApp");

        Assert.Null(other.Unprotect(cipher));
    }

    private ZipperAIQQ.Server.Config.DataProtectionSecretProtector CreateProtector(string applicationName)
    {
        var directory = new DirectoryInfo(_keysDirectory);
        Directory.CreateDirectory(directory.FullName);

        var provider = DataProtectionProvider.Create(
            directory,
            builder => builder.SetApplicationName(applicationName));

        return new ZipperAIQQ.Server.Config.DataProtectionSecretProtector(provider);
    }
}

/// <summary>内存版运行设置（与 QqBotActionsTests 里的同名帮手同口径，独立一份免得跨文件耦合）。</summary>
internal sealed class MemorySettings : IRuntimeSettingsStore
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

/// <summary>
/// 假保护器：输出形如 <c>enc:明文</c>。
/// </summary>
/// <remarks>
/// 刻意让密文"看得懂"：断言"库里存的不等于明文"时，一眼就能分清是产品代码没加密，
/// 还是假实现把明文原样吐回去。
/// </remarks>
internal sealed class FakeProtector : ISecretProtector
{
    private const string Prefix = "enc:";

    public string Encrypt(string plaintext) => Prefix + plaintext;

    public string Protect(string plaintext) => Encrypt(plaintext);

    public string? Unprotect(string? cipher) =>
        cipher is not null && cipher.StartsWith(Prefix, StringComparison.Ordinal)
            ? cipher[Prefix.Length..]
            : null;
}

/// <summary>只收审计的假配置库（本组用例不碰端点 / 角色）。</summary>
internal sealed class FakeConfigs : IConfigStore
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

/// <summary>不写盘的 Serilog 实例（测试里只求"别抛"）。</summary>
internal static class QuietLogger
{
    public static readonly Serilog.ILogger Instance = new Serilog.LoggerConfiguration().CreateLogger();
}
