using System.Globalization;
using System.Text.Json;
using Serilog;
using ZipperAIQQ.Server.Api;
using ZipperAIQQ.Server.Api.Handlers;
using ZipperAIQQ.Server.Contacts;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Sessions;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// B6.5 的三个 action：<c>previewSessionMigration</c> / <c>migrateSession</c> /
/// <c>revertSessionMigration</c>。
/// </summary>
/// <remarks>
/// 重点验「入参校验失败 = 400 + 可读中文原因」：客户端拿到原因要能自己修参数，
/// 而不是看到一句"服务端处理失败"。
/// </remarks>
[Collection(SessionMigrationCollection.Name)]
public sealed class SessionMigrationActionsTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private const string Legacy = "qq:p1001";
    private const string Target = "qqbot:pOPENID0001";

    private readonly string _dbPath = Path.Combine(
        Path.GetTempPath(), $"zipper-migrate-actions-{Guid.NewGuid():N}.db");

    private SqliteDatabase _db = null!;
    private SqliteSessionMigrationStore _store = null!;
    private SqliteConfigStore _configs = null!;

    public async Task InitializeAsync()
    {
        var connectionString = $"Data Source={_dbPath}";
        await new DatabaseInitializer(connectionString, Logger).InitializeAsync();

        _db = new SqliteDatabase(connectionString, Logger);
        _store = new SqliteSessionMigrationStore(_db);
        _configs = new SqliteConfigStore(_db);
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

    private PreviewSessionMigrationAction Preview() => new(_store);

    private MigrateSessionAction Migrate() => new(_store, _configs, new PassThroughNames(), Logger);

    private RevertSessionMigrationAction Revert() => new(_store, _configs, new PassThroughNames(), Logger);

    private static JsonElement Payload(object value) => JsonSerializer.SerializeToElement(value);

    // ─────────────────────────── 入参校验 ───────────────────────────

    [Fact]
    public async Task Preview_MissingFrom_Returns400WithChineseReason()
    {
        var ex = await Assert.ThrowsAsync<ApiException>(
            () => Preview().HandleAsync(Payload(new { to = Target }), CancellationToken.None));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
        Assert.Contains("from", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preview_BlankTo_Returns400()
    {
        var ex = await Assert.ThrowsAsync<ApiException>(
            () => Preview().HandleAsync(Payload(new { from = Legacy, to = "  " }), CancellationToken.None));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
        Assert.Contains("不能为空", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Migrate_NullPayload_Returns400()
    {
        var ex = await Assert.ThrowsAsync<ApiException>(
            () => Migrate().HandleAsync(JsonSerializer.SerializeToElement<object?>(null), CancellationToken.None));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
    }

    [Fact]
    public async Task Migrate_GroupSession_Returns400AndExplainsWhy()
    {
        var ex = await Assert.ThrowsAsync<ApiException>(
            () => Migrate().HandleAsync(
                Payload(new { from = "qq:g2002", to = Target }), CancellationToken.None));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
        Assert.Contains("群聊会话不迁移", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Migrate_MissingTarget_Returns400()
    {
        await SeedLegacyAsync();

        var ex = await Assert.ThrowsAsync<ApiException>(
            () => Migrate().HandleAsync(
                Payload(new { from = Legacy, to = "qqbot:pNOBODY" }), CancellationToken.None));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
        Assert.Contains("不存在", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Revert_UnknownMigration_Returns400()
    {
        var ex = await Assert.ThrowsAsync<ApiException>(
            () => Revert().HandleAsync(
                Payload(new { migrationId = "mig-nope" }), CancellationToken.None));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
        Assert.Contains("不存在", ex.Message, StringComparison.Ordinal);
    }

    // ─────────────────────────── 正常出参形状 ───────────────────────────

    [Fact]
    public async Task Preview_ReturnsTableRowsAndWarnings()
    {
        await SeedLegacyAsync();
        await SeedTargetAsync();
        await ExecAsync(
            """
            INSERT INTO SessionPersonas (SessionId, Name, Content, UpdatedAtMs)
            VALUES (@from, '旧', '旧人设', 1), (@to, '新', '新人设', 2);
            """,
            ("@from", Legacy),
            ("@to", Target));

        var result = await Preview().HandleAsync(
            Payload(new { from = Legacy, to = Target }), CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result, ApiJson.Options);

        Assert.Equal(Legacy, json.GetProperty("from").GetString());
        Assert.Equal(Target, json.GetProperty("to").GetString());

        var tables = json.GetProperty("tables");
        Assert.Equal(10, tables.GetArrayLength());
        Assert.Equal("Messages", tables[0].GetProperty("name").GetString());
        Assert.Equal(2, tables[0].GetProperty("rows").GetInt32());

        var warnings = json.GetProperty("warnings");
        Assert.Contains(
            warnings.EnumerateArray().Select(w => w.GetString() ?? string.Empty),
            w => w.Contains("人设冲突", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Migrate_Then_Revert_RoundTrips()
    {
        await SeedLegacyAsync();
        await SeedTargetAsync();

        var migrated = await Migrate().HandleAsync(
            Payload(new { from = Legacy, to = Target }), CancellationToken.None);

        var migratedJson = JsonSerializer.SerializeToElement(migrated, ApiJson.Options);
        Assert.True(migratedJson.GetProperty("ok").GetBoolean());

        var migrationId = migratedJson.GetProperty("migrationId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(migrationId));
        Assert.Equal(10, migratedJson.GetProperty("tables").GetArrayLength());
        Assert.Equal(2, await CountAsync("Messages", Target));

        var reverted = await Revert().HandleAsync(
            Payload(new { migrationId }), CancellationToken.None);

        var revertedJson = JsonSerializer.SerializeToElement(reverted, ApiJson.Options);
        Assert.True(revertedJson.GetProperty("ok").GetBoolean());
        Assert.Equal(migrationId, revertedJson.GetProperty("migrationId").GetString());
        Assert.Equal(2, await CountAsync("Messages", Legacy));
        Assert.Equal(0, await CountAsync("Messages", Target));

        // 审计两条：迁移 + 回滚
        var audit = await _configs.ListAuditAsync(10);
        Assert.Contains(audit, a => a.Action == "migrateSession");
        Assert.Contains(audit, a => a.Action == "revertSessionMigration");
    }

    // ─────────────────────────── 造数 ───────────────────────────

    private Task SeedLegacyAsync() =>
        ExecAsync(
            """
            INSERT INTO Messages (
                Platform, SessionId, ChatType, ChatId, MessageId, SenderUserId, SenderIsFriend,
                PlainText, SegmentsJson, SentAtMs, ReceivedAtMs
            ) VALUES ('qq', @sid, 0, '1001', 'm1', '1001', 1, '第一句', '[]', 1, 1),
                     ('qq', @sid, 0, '1001', 'm2', '1001', 1, '第二句', '[]', 2, 2);

            INSERT INTO Sessions (SessionId, Platform, ChatType, ChatId, CreatedAtMs, LastActiveAtMs)
            VALUES (@sid, 'qq', 0, '1001', 1, 2);
            """,
            ("@sid", Legacy));

    private Task SeedTargetAsync() =>
        ExecAsync(
            """
            INSERT INTO Sessions (SessionId, Platform, ChatType, ChatId, CreatedAtMs, LastActiveAtMs)
            VALUES (@sid, 'qqbot', 0, 'OPENID0001', 3, 4);

            INSERT INTO Notices (SessionId, Platform, ChatType, ChatId, NoticeType, RawType, OccurredAtMs)
            VALUES (@sid, 'qqbot', 0, 'OPENID0001', 1, 'poke', 5);
            """,
            ("@sid", Target));

    private Task ExecAsync(string sql, params (string Name, object? Value)[] parameters) =>
        _db.WriteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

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

    private sealed class PassThroughNames : ISessionNameResolver
    {
        public Task<IReadOnlyDictionary<string, string>> ResolveAsync(
            IReadOnlyCollection<string> sessionIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                sessionIds.ToDictionary(id => id, id => id, StringComparer.Ordinal));

        public void Invalidate()
        {
        }
    }
}
