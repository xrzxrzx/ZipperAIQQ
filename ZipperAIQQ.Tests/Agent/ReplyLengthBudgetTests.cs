using ZipperAIQQ.Agent.Express;
using ZipperAIQQ.Agent.Length;
using ZipperAIQQ.Agent.Security;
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

    // ── ⑨ A-23 硬上限：表达档位放大之后仍不许突破单聊 4 次 ──

    [Fact]
    public void Explicit_level_in_private_chat_is_capped_at_the_official_limit()
    {
        var options = new ReplyLengthOptions();

        // 先放：Normal 3 → 6（露骨档 ×2.0，档位确实生效了）
        var scaled = ReplyLengthPolicy.ApplyExpress(
            ReplyLengthPolicy.BudgetFor(ReplyLengthScene.Normal, options), ExpressLevel.Explicit);
        Assert.Equal(6, scaled.MaxMessages);

        // 再夹：单聊 + 官方 qqbot → 回到 4（官方被动回复最多 4 次，第 5 条必然发不出去）
        var capped = ReplyLengthPolicy.ApplyPrivateChatCap(
            scaled, ToolPlatforms.QqBotId, ChatType.Private, options.Current);

        Assert.True(capped.MaxMessages <= 4, $"单聊一轮最多 4 条，实际 {capped.MaxMessages}");
        Assert.Equal(4, capped.MaxMessages);

        // 只夹条数：字数该放仍然放（露骨档 600 → 1200 不被这条平台规则吞掉）
        Assert.Equal(scaled.MaxChars, capped.MaxChars);
        Assert.Equal(1_200, capped.MaxChars);
    }

    [Fact]
    public void Long_budget_with_explicit_level_is_capped_too()
    {
        var options = new ReplyLengthOptions();

        var scaled = ReplyLengthPolicy.ApplyExpress(
            ReplyLengthPolicy.BudgetFor(ReplyLengthScene.Long, options), ExpressLevel.Explicit);
        Assert.Equal(10, scaled.MaxMessages);   // 5 × 2.0：A-23 的「Long 也不超过 5 条」已经破了

        var capped = ReplyLengthPolicy.ApplyPrivateChatCap(
            scaled, ToolPlatforms.QqBotId, ChatType.Private, options.Current);

        Assert.Equal(4, capped.MaxMessages);
    }

    [Theory]
    [InlineData(ExpressLevel.Daily)]
    [InlineData(ExpressLevel.Close)]
    [InlineData(ExpressLevel.Explicit)]
    public void Private_chat_never_exceeds_the_limit_after_express_scaling(ExpressLevel level)
    {
        // 三个场景 × 三个档位：夹完都必须 ≤ 4（原来只测了基础档，放大后的值没人盯）
        var options = new ReplyLengthOptions();

        foreach (var scene in new[]
                 {
                     ReplyLengthScene.Short, ReplyLengthScene.Normal, ReplyLengthScene.Long,
                 })
        {
            var budget = ReplyLengthPolicy.ApplyPrivateChatCap(
                ReplyLengthPolicy.ApplyExpress(ReplyLengthPolicy.BudgetFor(scene, options), level),
                ToolPlatforms.QqBotId,
                ChatType.Private,
                options.Current);

            Assert.True(budget.MaxMessages <= 4, $"{scene} @ {level} 突破单聊 4 次上限：{budget.MaxMessages}");
        }
    }

    [Fact]
    public void Group_chat_is_not_capped()
    {
        var options = new ReplyLengthOptions();
        var scaled = ReplyLengthPolicy.ApplyExpress(
            ReplyLengthPolicy.BudgetFor(ReplyLengthScene.Normal, options), ExpressLevel.Explicit);

        // 群聊没有 4 次上限：该放的照放（否则露骨档在群里等于没生效）
        var result = ReplyLengthPolicy.ApplyPrivateChatCap(
            scaled, ToolPlatforms.QqBotId, ChatType.Group, options.Current);

        Assert.Equal(6, result.MaxMessages);
    }

    [Theory]
    [InlineData(ToolPlatforms.QqId)]        // NapCat / OneBot
    [InlineData(ToolPlatforms.DouyinId)]
    public void Other_platforms_in_private_chat_are_not_capped(string platform)
    {
        var options = new ReplyLengthOptions();
        var scaled = ReplyLengthPolicy.ApplyExpress(
            ReplyLengthPolicy.BudgetFor(ReplyLengthScene.Normal, options), ExpressLevel.Explicit);

        var result = ReplyLengthPolicy.ApplyPrivateChatCap(
            scaled, platform, ChatType.Private, options.Current);

        Assert.Equal(6, result.MaxMessages);
    }

    [Fact]
    public void Cap_comes_from_config_and_defaults_to_four()
    {
        // 不传配置 → 默认 4
        Assert.Equal(
            4,
            ReplyLengthPolicy.ApplyPrivateChatCap(
                new ReplyLengthBudget(100, 10), ToolPlatforms.QqBotId, ChatType.Private).MaxMessages);

        // 配置值生效
        var config = new ReplyLengthConfig { PrivateChatMaxMessages = 2 };
        Assert.Equal(
            2,
            ReplyLengthPolicy.ApplyPrivateChatCap(
                new ReplyLengthBudget(100, 10), ToolPlatforms.QqBotId, ChatType.Private, config).MaxMessages);

        // 脏值（0 / 负数）归一化成 1：夹成 0 条等于模型永远发不出话
        Assert.Equal(1, new ReplyLengthConfig { PrivateChatMaxMessages = 0 }.Normalize().PrivateChatMaxMessages);
        Assert.Equal(1, new ReplyLengthConfig { PrivateChatMaxMessages = -3 }.Normalize().PrivateChatMaxMessages);

        // 已经小于上限的预算不该被抬高
        Assert.Equal(
            1,
            ReplyLengthPolicy.ApplyPrivateChatCap(
                new ReplyLengthBudget(120, 1), ToolPlatforms.QqBotId, ChatType.Private, config).MaxMessages);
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
