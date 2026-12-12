using System.Globalization;
using Serilog;
using ZipperAIQQ.Server.Access;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Server.Identity;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Sessions;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// B6.5 自动路径：主人绑定成功后把「旧主人私聊」的历史搬到官方平台。
/// </summary>
/// <remarks>
/// <para>
/// 这条路径的关键不是"能迁"，而是**迁不了的时候也不许影响绑定** ——
/// 所以一半用例在验"失败/跳过时静默返回"。
/// </para>
/// <para>
/// 标 <c>[Collection]</c>：迁移锁是进程级的，与其它迁移用例并行会互相撞锁。
/// </para>
/// </remarks>
[Collection(SessionMigrationCollection.Name)]
public sealed class QqBotOwnerMigrationTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private const string LegacyOwnerQq = "1001";
    private const string LegacySession = "qq:p1001";
    private const string NewOwnerOpenId = "OPENID0001";
    private const string NewSession = "qqbot:pOPENID0001";

    private readonly string _dbPath = Path.Combine(
        Path.GetTempPath(), $"zipper-owner-migrate-{Guid.NewGuid():N}.db");

    private SqliteDatabase _db = null!;
    private SqliteRuntimeSettingsStore _settings = null!;
    private SqliteConfigStore _configs = null!;
    private SqliteSessionMigrationStore _migrations = null!;

    public async Task InitializeAsync()
    {
        var connectionString = $"Data Source={_dbPath}";
        await new DatabaseInitializer(connectionString, Logger).InitializeAsync();

        _db = new SqliteDatabase(connectionString, Logger);
        _settings = new SqliteRuntimeSettingsStore(_db);
        _configs = new SqliteConfigStore(_db);
        _migrations = new SqliteSessionMigrationStore(_db);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();

        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
            // 连接池可能还持有句柄
        }
    }

    [Fact]
    public async Task Migrate_LegacyOwnerChatExists_MovesHistoryToOfficialSession()
    {
        await SeedLegacyOwnerAsync();
        await SeedLegacyMessagesAsync();

        var report = await Service().TryMigrateOwnerPrivateChatAsync(NewOwnerOpenId);

        Assert.Equal(OwnerPrivateChatMigrationOutcome.Migrated, report.Outcome);
        Assert.True(report.Migrated);
        Assert.NotNull(report.Result);

        Assert.Equal(0, await CountAsync("Messages", LegacySession));
        Assert.Equal(3, await CountAsync("Messages", NewSession));

        // 目标会话在库里原本不存在 → 自动路径创建它（这是唯一允许创建目标的场景）
        Assert.True(await _migrations.SessionExistsAsync(NewSession));

        // 审计：迁移这件事必须留痕（谁、迁了什么）
        var audit = await _configs.ListAuditAsync(10);
        Assert.Contains(audit, a => a.Action == "migrateSessionAuto");
    }

    [Fact]
    public async Task Migrate_NoLegacyOwner_ReturnsSilently()
    {
        await SeedLegacyMessagesAsync();

        var report = await Service().TryMigrateOwnerPrivateChatAsync(NewOwnerOpenId);

        Assert.Equal(OwnerPrivateChatMigrationOutcome.NoLegacyOwner, report.Outcome);
        Assert.Null(report.Result);

        // 什么都没动
        Assert.Equal(3, await CountAsync("Messages", LegacySession));
    }

    [Fact]
    public async Task Migrate_LegacyOwnerNeverTalked_ReturnsSilently()
    {
        await _settings.SetAsync(AccessKeys.Owner(AccessKeys.DefaultPlatform), LegacyOwnerQq);

        var report = await Service().TryMigrateOwnerPrivateChatAsync(NewOwnerOpenId);

        Assert.Equal(OwnerPrivateChatMigrationOutcome.NoLegacyChat, report.Outcome);
        Assert.False(await _migrations.SessionExistsAsync(NewSession));
    }

    [Fact]
    public async Task Migrate_SwitchOff_OnlyLeavesManualPath()
    {
        await SeedLegacyOwnerAsync();
        await SeedLegacyMessagesAsync();
        await _settings.SetAsync(QqBotOwnerMigration.AutoMigrateKey, "false");

        var report = await Service().TryMigrateOwnerPrivateChatAsync(NewOwnerOpenId);

        Assert.Equal(OwnerPrivateChatMigrationOutcome.Disabled, report.Outcome);
        Assert.Equal(3, await CountAsync("Messages", LegacySession));
    }

    [Fact]
    public async Task Migrate_StoreThrows_IsSwallowedAndReportedAsFailed()
    {
        await SeedLegacyOwnerAsync();
        await SeedLegacyMessagesAsync();

        var service = new QqBotOwnerMigration(
            new ThrowingMigrationStore(),
            _settings,
            _configs,
            new SameNames(),
            Logger);

        // 绑定成功路径上调用它：**绝不能抛**，否则"迁移失败"会变成"绑定失败"
        var report = await service.TryMigrateOwnerPrivateChatAsync(NewOwnerOpenId);

        Assert.Equal(OwnerPrivateChatMigrationOutcome.Failed, report.Outcome);
        Assert.Contains("不影响绑定", report.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Migrate_SecondCall_DoesNotDoubleMigrate()
    {
        await SeedLegacyOwnerAsync();
        await SeedLegacyMessagesAsync();

        var service = Service();
        var first = await service.TryMigrateOwnerPrivateChatAsync(NewOwnerOpenId);

        // 旧会话已经空了 ⇒ 第二次没有可迁的东西，静默返回
        var second = await service.TryMigrateOwnerPrivateChatAsync(NewOwnerOpenId);

        Assert.Equal(OwnerPrivateChatMigrationOutcome.Migrated, first.Outcome);
        Assert.Equal(OwnerPrivateChatMigrationOutcome.NoLegacyChat, second.Outcome);
        Assert.Equal(3, await CountAsync("Messages", NewSession));
    }

    // ─────────────────────────── 造数 ───────────────────────────

    private QqBotOwnerMigration Service() =>
        new(_migrations, _settings, _configs, new SameNames(), Logger);

    private Task SeedLegacyOwnerAsync() =>
        _settings.SetAsync(AccessKeys.Owner(AccessKeys.DefaultPlatform), LegacyOwnerQq);

    private Task SeedLegacyMessagesAsync() =>
        _db.WriteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Messages (
                    Platform, SessionId, ChatType, ChatId, MessageId, SenderUserId, SenderIsFriend,
                    PlainText, SegmentsJson, SentAtMs, ReceivedAtMs
                ) VALUES
                    ('qq', @sid, 0, @chatId, 'm1', @chatId, 1, '早上好', '[]', 1, 1),
                    ('qq', @sid, 0, @chatId, 'm2', @chatId, 1, '今天很累', '[]', 2, 2),
                    ('qq', @sid, 0, @chatId, 'm3', @chatId, 1, '晚安', '[]', 3, 3);
                """;
            cmd.Parameters.AddWithValue("@sid", LegacySession);
            cmd.Parameters.AddWithValue("@chatId", LegacyOwnerQq);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        });

    private Task<int> CountAsync(string table, string sessionId) =>
        _db.ReadAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE SessionId = @sid;";
            cmd.Parameters.AddWithValue("@sid", sessionId);
            var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        });

    // ─────────────────────────── 测试替身 ───────────────────────────

    /// <summary>显示名解析：本组用例不关心名字，只要不抛就行。</summary>
    private sealed class SameNames : ISessionNameResolver
    {
        public Task<IReadOnlyDictionary<string, string>> ResolveAsync(
            IReadOnlyCollection<string> sessionIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                sessionIds.ToDictionary(id => id, id => id, StringComparer.Ordinal));

        public void Invalidate()
        {
        }
    }

    /// <summary>迁移必炸的存储：验"失败也不抛"。</summary>
    private sealed class ThrowingMigrationStore : ISessionMigrationStore
    {
        public Task<SessionMigrationPreview> PreviewAsync(
            string from, string to, CancellationToken ct = default) =>
            throw new SessionMigrationException("预演失败（测试替身）");

        public Task<SessionMigrationResult> MigrateAsync(
            string from, string to, bool createTargetSession = false, CancellationToken ct = default) =>
            throw new InvalidOperationException("数据库炸了（测试替身）");

        public Task<SessionMigrationResult> RevertAsync(
            string migrationId, CancellationToken ct = default) =>
            throw new SessionMigrationException("回滚失败（测试替身）");

        public Task<bool> SessionExistsAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult(true);
    }
}
