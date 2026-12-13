using Serilog;
using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Notices;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// B7：通知开关的**平台段跟着现役通道换**（B6 NapCat 下线，QQ 变成 <c>qqbot</c>）之后，
/// 旧键必须还读得出来、新值只写新键。
/// </summary>
/// <remarks>
/// <para>
/// 这组用例盯的是那个**静默回归**：客户端按 <c>qq</c> 写、运行时按 <c>qqbot</c> 读 ⇒
/// 用户配的通知开关一条都不生效，日志里一句错误都没有。所以断言的都是**键名字面量**
/// （<c>notice.reply:qqbot:Poke</c> / <c>notice.reply:qq:Poke</c> / <c>notice.reply:Poke</c>），
/// 这个文件本身就是键形态的契约。
/// </para>
/// <para>
/// 被测对象是 <see cref="NoticeSettings"/>：它是通知开关的**唯一读写口径**
/// （<c>getBehavior</c> / <c>setBehavior</c> / <c>/notice</c> / <c>NoticeResponder</c> 全走它），
/// 所以在这里钉住回退链等于把四处都钉住了。
/// </para>
/// </remarks>
public sealed class NoticeLegacyKeysTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private readonly string _dbPath;
    private readonly SqliteDatabase _db;
    private readonly SqliteRuntimeSettingsStore _settings;

    public NoticeLegacyKeysTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-notice-legacy-{Guid.NewGuid():N}.db");
        _db = new SqliteDatabase($"Data Source={_dbPath}", Logger);
        _settings = new SqliteRuntimeSettingsStore(_db);
    }

    public Task InitializeAsync() =>
        new DatabaseInitializer($"Data Source={_dbPath}", Logger).InitializeAsync();

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }

    // ─────────────────── ④ 平台归属：QQ 语义现在归 qqbot ───────────────────

    [Fact]
    public void PlatformOf_ReportsTheLiveQqPlatform()
    {
        // 以前这里返回 "qq"（NapCat 时代）。B6 之后通知从 qqbot 来，
        // 归属不跟着变就是"写一端、读另一端"的静默失效。
        Assert.Equal("qqbot", NoticeCatalog.PlatformOf(NoticeType.MessageRecalled));
        Assert.Equal("qqbot", NoticeCatalog.PlatformOf(NoticeType.Poke));
        Assert.Equal("qqbot", NoticeCatalog.QqPlatform);

        // 抖音那 4 个语义类型不受影响
        Assert.Equal("douyin", NoticeCatalog.PlatformOf(NoticeType.DouyinMemberChanged));

        // 分组用的 ForPlatform 也跟着走：名字换了，桶没空
        Assert.Contains(NoticeType.Poke, NoticeCatalog.ForPlatform("qqbot"));
        Assert.Empty(NoticeCatalog.ForPlatform("qq"));
    }

    // ─────────────────── ① 新键命中 ───────────────────

    [Fact]
    public async Task ReadsTheCurrentPlatformKey()
    {
        await _settings.SetAsync("notice.reply:qqbot:Poke", "1");
        await _settings.SetAsync("notice.reply:qqbot:GroupBan", "0");

        Assert.True(NoticeSettings.IsOn(
            await NoticeSettings.ReadAsync(_settings, "qqbot", NoticeType.Poke)));
        Assert.False(NoticeSettings.IsOn(
            await NoticeSettings.ReadAsync(_settings, "qqbot", NoticeType.GroupBan)));

        // 没写过的键 = 关（默认值语义没变）
        Assert.Null(await NoticeSettings.ReadAsync(_settings, "qqbot", NoticeType.MessageRecalled));
    }

    // ─────────────────── ② 只有旧键时仍生效 ───────────────────

    [Fact]
    public async Task ReadsThePreviousChannelKeyWhenTheNewOneIsAbsent()
    {
        // B6 之前的客户端 / /notice 写的就是这个键
        await _settings.SetAsync("notice.reply:qq:Poke", "1");

        Assert.True(NoticeSettings.IsOn(
            await NoticeSettings.ReadAsync(_settings, "qqbot", NoticeType.Poke)));

        // 惰性迁移：读一次不许偷偷造出新键
        Assert.Null(await _settings.GetAsync("notice.reply:qqbot:Poke"));
    }

    [Fact]
    public async Task ReadsTheSinglePlatformKeyWhenBothPlatformKeysAreAbsent()
    {
        // 更早的单平台时代：只有裸键
        await _settings.SetAsync("notice.reply:GroupBan", "1");

        Assert.True(NoticeSettings.IsOn(
            await NoticeSettings.ReadAsync(_settings, "qqbot", NoticeType.GroupBan)));

        Assert.Null(await _settings.GetAsync("notice.reply:qqbot:GroupBan"));
        Assert.Null(await _settings.GetAsync("notice.reply:qq:GroupBan"));
    }

    [Fact]
    public async Task DoesNotFallBackForDouyin()
    {
        // 旧键是 QQ 建的单平台时代产物：抖音读到就是串了平台
        await _settings.SetAsync("notice.reply:qq:Poke", "1");
        await _settings.SetAsync("notice.reply:Poke", "1");

        Assert.Null(await NoticeSettings.ReadAsync(_settings, "douyin", NoticeType.Poke));
    }

    // ─────────────────── ③ 新键存在时旧键不覆盖新键 ───────────────────

    [Fact]
    public async Task CurrentKeyWinsOverEveryLegacyKey()
    {
        await _settings.SetAsync("notice.reply:qq:Poke", "1");
        await _settings.SetAsync("notice.reply:Poke", "1");
        await _settings.SetAsync("notice.reply:qqbot:Poke", "0");

        // 三级链的优先级：现役 → 上一代 → 裸键。写成"任一为真就算开"是另一种 bug
        Assert.False(NoticeSettings.IsOn(
            await NoticeSettings.ReadAsync(_settings, "qqbot", NoticeType.Poke)));

        // 上一代键存在时，也不再往下读裸键
        await _settings.SetAsync("notice.reply:qqbot:GroupBan", "0");
        await _settings.SetAsync("notice.reply:qq:GroupBan", "1");
        await _settings.SetAsync("notice.reply:GroupBan", "0");

        Assert.False(NoticeSettings.IsOn(
            await NoticeSettings.ReadAsync(_settings, "qqbot", NoticeType.GroupBan)));
    }

    // ─────────────────── 写：只写现役键，旧键原样不动 ───────────────────

    [Fact]
    public async Task WriteTouchesOnlyTheCurrentPlatformKey()
    {
        // 用户以前配好的两代旧值
        await _settings.SetAsync("notice.reply:qq:Poke", "0");
        await _settings.SetAsync("notice.reply:Poke", "0");

        await NoticeSettings.WriteAsync(_settings, "qqbot", NoticeType.Poke, enabled: true);

        Assert.Equal("1", await _settings.GetAsync("notice.reply:qqbot:Poke"));

        // **不双写**：旧键保持原值，不被这一次保存改写
        Assert.Equal("0", await _settings.GetAsync("notice.reply:qq:Poke"));
        Assert.Equal("0", await _settings.GetAsync("notice.reply:Poke"));
    }

    [Fact]
    public void PlatformIdsComeFromTheSharedRegistry()
    {
        // 平台标识只许有一处定义：这里钉住"上一条通道"与"现役平台"都引注册表里的常量，
        // 而不是各写一份字面量（两份迟早漂）
        Assert.Equal(ToolPlatforms.QqId, NoticeSettings.PreviousQqPlatform);
        Assert.Equal(ToolPlatforms.QqBotId, NoticeCatalog.QqPlatform);
    }
}
