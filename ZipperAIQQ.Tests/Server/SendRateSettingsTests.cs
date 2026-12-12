using Serilog;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Channel.Throttling;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// B5：发送频率参数的默认值、YAML 入口与"改完立即生效"。
/// </summary>
/// <remarks>
/// 这个文件盯的是 A-21（显式设过老三键的部署行为不变 + 没设过的走新默认）
/// 与 A-22 的发送侧（参数来源每次发送现取）。
/// </remarks>
public sealed class SendRateSettingsTests
{
    private sealed class FakeSettings(Dictionary<string, string> values) : IRuntimeSettingsStore
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(values.TryGetValue(key, out var value) ? value : null);

        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            values[key] = value;
            return Task.CompletedTask;
        }
    }

    private static ServerOptions MinimalOptions() => new()
    {
        NapCatWebSocketUrl = "ws://127.0.0.1:3001",
        LlmApiKey = "test-key",
        LlmBaseUrl = "https://example.invalid",
        LlmModel = "test-model",
    };

    /// <summary>写一份最小可用 YAML（必需项都在），交给加载器读。</summary>
    private static ServerOptions LoadYaml(string extraYaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"zipper-send-{Guid.NewGuid():N}.yaml");

        var yaml = """
            napcat:
              wsUrl: "ws://127.0.0.1:3001"
            llm:
              apiKey: "test-key"
              baseUrl: "https://example.invalid"
              model: "test-model"

            """ + extraYaml;

        try
        {
            File.WriteAllText(path, yaml, new System.Text.UTF8Encoding(false));
            return ServerConfigLoader.Load(path);
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // 临时文件删不掉不影响结论
            }
        }
    }

    // ── ⑦ / A-21：默认值 ──

    [Fact]
    public void Defaults_match_the_decided_table()
    {
        var options = MinimalOptions();

        Assert.Equal(1_200, options.SendIntervalMs);
        Assert.Equal(4, options.MaxConsecutive);
        Assert.Equal(15_000, options.CooldownMs);
        Assert.Equal(14, options.SendPerTargetPerMinute);
        Assert.Equal(800, options.SendPerTargetPerDay);
        Assert.Equal(3, options.SendBurst);

        Assert.Equal(new ReplyLengthBudget(120, 1), options.ReplyLength.Short);
        Assert.Equal(new ReplyLengthBudget(600, 3), options.ReplyLength.Normal);
        Assert.Equal(new ReplyLengthBudget(1500, 5), options.ReplyLength.Long);
    }

    [Fact]
    public void Record_defaults_equal_the_channel_side_defaults()
    {
        // 两处默认值必须一致（漂了就是"配置说 1200、实际跑 300"这类最难查的问题）
        var options = MinimalOptions();
        var rate = new SendRateOptions();

        Assert.Equal(rate.GlobalIntervalMs, options.SendIntervalMs);
        Assert.Equal(rate.MaxConsecutive, options.MaxConsecutive);
        Assert.Equal(rate.CooldownMs, options.CooldownMs);
        Assert.Equal(rate.PerTargetPerMinute, options.SendPerTargetPerMinute);
        Assert.Equal(rate.PerTargetPerDay, options.SendPerTargetPerDay);
        Assert.Equal(rate.Burst, options.SendBurst);
    }

    // ── A-21：显式设过老三键的部署保持自己的值 ──

    [Fact]
    public void Yaml_with_explicit_old_keys_keeps_them()
    {
        var options = LoadYaml("""
            limits:
              sendIntervalMs: 300
              maxConsecutive: 10
              cooldownMs: 10000
            """);

        Assert.Equal(300, options.SendIntervalMs);
        Assert.Equal(10, options.MaxConsecutive);
        Assert.Equal(10_000, options.CooldownMs);

        // 没显式设过的新键仍是新默认
        Assert.Equal(14, options.SendPerTargetPerMinute);
        Assert.Equal(800, options.SendPerTargetPerDay);
        Assert.Equal(3, options.SendBurst);
    }

    [Fact]
    public void Yaml_without_those_keys_uses_the_new_defaults()
    {
        var options = LoadYaml("""
            limits:
              fileMaxBytes: 1024
            """);

        Assert.Equal(1_200, options.SendIntervalMs);
        Assert.Equal(4, options.MaxConsecutive);
        Assert.Equal(15_000, options.CooldownMs);
    }

    [Fact]
    public void Yaml_maps_the_new_send_and_reply_keys()
    {
        var options = LoadYaml("""
            limits:
              perTargetPerMinute: 20
              perTargetPerDay: 500
              burst: 2
            reply:
              shortChars: 80
              shortMessages: 1
              normalChars: 400
              normalMessages: 2
              longChars: 1000
              longMessages: 4
            """);

        Assert.Equal(20, options.SendPerTargetPerMinute);
        Assert.Equal(500, options.SendPerTargetPerDay);
        Assert.Equal(2, options.SendBurst);

        Assert.Equal(new ReplyLengthBudget(80, 1), options.ReplyLength.Short);
        Assert.Equal(new ReplyLengthBudget(400, 2), options.ReplyLength.Normal);
        Assert.Equal(new ReplyLengthBudget(1000, 4), options.ReplyLength.Long);
    }

    // ── ⑧ / A-22：运行期改完立即生效（不用重启）──

    [Fact]
    public async Task Source_rereads_runtime_settings_so_changes_apply_without_restart()
    {
        var settings = new FakeSettings([]);
        var source = new SendRateOptionsSource(settings, MinimalOptions(), new LoggerConfiguration().CreateLogger());

        var before = await source.GetAsync();
        Assert.Equal(1_200, before.GlobalIntervalMs);

        // 等价于客户端在「运行与行为」页点了保存
        await settings.SetAsync("send.intervalMs", "2500");
        await settings.SetAsync("send.perTargetPerMinute", "6");
        await settings.SetAsync("send.burst", "1");

        var after = await source.GetAsync();

        Assert.Equal(2_500, after.GlobalIntervalMs);
        Assert.Equal(6, after.PerTargetPerMinute);
        Assert.Equal(1, after.Burst);
    }

    [Fact]
    public async Task Source_falls_back_to_startup_values_when_nothing_is_stored()
    {
        var settings = new FakeSettings([]);
        var bootstrap = MinimalOptions() with { SendIntervalMs = 900, SendBurst = 2 };
        var source = new SendRateOptionsSource(settings, bootstrap, new LoggerConfiguration().CreateLogger());

        var current = await source.GetAsync();

        Assert.Equal(900, current.GlobalIntervalMs);
        Assert.Equal(2, current.Burst);
    }

    [Fact]
    public void Numeric_settings_schema_exposes_the_new_keys()
    {
        // 客户端「运行与行为」页是 schema 驱动的：这些键进不了白名单就等于改不了
        foreach (var key in new[]
                 {
                     "send.perTargetPerMinute",
                     "send.perTargetPerDay",
                     "send.burst",
                     "reply.lengthShortChars",
                     "reply.lengthShortMessages",
                     "reply.lengthNormalChars",
                     "reply.lengthNormalMessages",
                     "reply.lengthLongChars",
                     "reply.lengthLongMessages",
                 })
        {
            Assert.NotNull(ZipperAIQQ.Server.Config.NumericSettingsSchema.Find(key));
        }

        // 老三键的默认值也要跟着换（否则界面上显示的还是 300 / 10 / 10000）
        Assert.Equal(1_200, ZipperAIQQ.Server.Config.NumericSettingsSchema.Find("send.intervalMs")!.Default);
        Assert.Equal(4, ZipperAIQQ.Server.Config.NumericSettingsSchema.Find("send.maxConsecutive")!.Default);
        Assert.Equal(15_000, ZipperAIQQ.Server.Config.NumericSettingsSchema.Find("send.cooldownMs")!.Default);
    }
}
