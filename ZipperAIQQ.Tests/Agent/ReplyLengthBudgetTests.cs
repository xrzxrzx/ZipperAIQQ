using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// B5：条数预算的新默认值、配置入口与热生效（A-22 / A-23）。
/// </summary>
public sealed class ReplyLengthBudgetTests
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

    // ── ⑦ 新默认值（G5 拍板：120·1 / 600·3 / 1500·5）──

    [Fact]
    public void Defaults_match_the_decided_table()
    {
        var options = new ReplyLengthOptions();

        Assert.Equal(new ReplyLengthBudget(120, 1), options.Short);
        Assert.Equal(new ReplyLengthBudget(600, 3), options.Normal);
        Assert.Equal(new ReplyLengthBudget(1500, 5), options.Long);
    }

    [Fact]
    public void Normal_budget_never_exceeds_the_official_private_reply_limit()
    {
        // A-23：官方单聊被动回复上限 4 次 —— 常规一轮 3 条（≤ 4），长回复也不超过 5 条
        var options = new ReplyLengthOptions();

        Assert.True(options.Normal.MaxMessages <= 4, "常规预算必须 ≤ 官方单聊 4 次上限");
        Assert.True(options.Long.MaxMessages <= 5, "长预算也不该突破 5 条");

        Assert.Equal(
            new ReplyLengthBudget(600, 3),
            ReplyLengthPolicy.BudgetFor(ReplyLengthScene.Normal, options));
    }

    // ── ⑧ 热生效：同一个实例换快照，调用方（ChatAgent）不用重新装配 ──

    [Fact]
    public void Apply_swaps_the_live_snapshot_without_recreating_the_holder()
    {
        var live = new ReplyLengthOptions();

        // ChatAgent 拿到的是同一个对象引用（池构建时就捕获了），
        // 所以这里不 new 新对象，只替换里面的快照
        Assert.True(live.Apply(new ReplyLengthConfig { Normal = new ReplyLengthBudget(400, 1) }));
        Assert.Equal(1, ReplyLengthPolicy.BudgetFor(ReplyLengthScene.Normal, live).MaxMessages);

        // 同样的值再来一次：不算变化（不刷日志）
        Assert.False(live.Apply(new ReplyLengthConfig { Normal = new ReplyLengthBudget(400, 1) }));

        // 改回去也立刻生效
        Assert.True(live.Apply(new ReplyLengthConfig()));
        Assert.Equal(3, ReplyLengthPolicy.BudgetFor(ReplyLengthScene.Normal, live).MaxMessages);
    }

    [Fact]
    public void Config_normalizes_nonsense_budgets()
    {
        var config = new ReplyLengthConfig
        {
            Short = new ReplyLengthBudget(0, 0),
            Normal = new ReplyLengthBudget(-5, -1),
        }.Normalize();

        Assert.Equal(new ReplyLengthBudget(1, 1), config.Short);
        Assert.Equal(new ReplyLengthBudget(1, 1), config.Normal);
    }

    // ── 配置入口：运行期键优先，没写过回落启动值 ──

    [Fact]
    public async Task ReadAsync_takes_runtime_keys_and_falls_back_to_startup()
    {
        var settings = new FakeSettings(new Dictionary<string, string>
        {
            [ReplyLengthSettings.NormalMessagesKey] = "1",
            [ReplyLengthSettings.LongCharsKey] = "900",
        });

        var config = await ReplyLengthSettings.ReadAsync(settings, new ReplyLengthConfig());

        Assert.Equal(1, config.Normal.MaxMessages);         // 运行期改过的
        Assert.Equal(600, config.Normal.MaxChars);         // 没写 → 启动值
        Assert.Equal(900, config.Long.MaxChars);           // 运行期改过的
        Assert.Equal(5, config.Long.MaxMessages);          // 没写 → 启动值
        Assert.Equal(new ReplyLengthBudget(120, 1), config.Short);
    }

    [Fact]
    public async Task ReadAsync_survives_garbage_values()
    {
        var settings = new FakeSettings(new Dictionary<string, string>
        {
            [ReplyLengthSettings.ShortMessagesKey] = "不是数字",
            [ReplyLengthSettings.NormalMessagesKey] = "0",
        });

        var config = await ReplyLengthSettings.ReadAsync(settings, new ReplyLengthConfig());

        Assert.Equal(1, config.Short.MaxMessages);         // 认不出来的值回落启动值
        Assert.Equal(1, config.Normal.MaxMessages);        // 0 会被归一化成 1（否则永远发不出话）
    }

    [Fact]
    public void Settings_keys_match_the_documented_names()
    {
        // 键名是**对外口径**（客户端「运行与行为」页按它读写），改名字要同步迁移
        Assert.Equal("reply.lengthShortChars", ReplyLengthSettings.ShortCharsKey);
        Assert.Equal("reply.lengthShortMessages", ReplyLengthSettings.ShortMessagesKey);
        Assert.Equal("reply.lengthNormalChars", ReplyLengthSettings.NormalCharsKey);
        Assert.Equal("reply.lengthNormalMessages", ReplyLengthSettings.NormalMessagesKey);
        Assert.Equal("reply.lengthLongChars", ReplyLengthSettings.LongCharsKey);
        Assert.Equal("reply.lengthLongMessages", ReplyLengthSettings.LongMessagesKey);
    }
}
