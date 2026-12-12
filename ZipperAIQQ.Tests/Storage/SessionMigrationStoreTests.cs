using System.Globalization;
using Microsoft.Data.Sqlite;
using Serilog;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Sessions;

namespace ZipperAIQQ.Tests.Storage;

/// <summary>
/// B6.5：历史会话迁移 —— 守卫 / 改写 / 冲突 / 回滚 / 并发。
/// </summary>
/// <remarks>
/// <para>
/// 用**临时文件**库（不是 <c>:memory:</c>）：<see cref="SqliteDatabase"/> 每次读写都开新连接，
/// 内存库的生命周期跟着连接走，关掉就没了。
/// </para>
/// <para>
/// 标上 <c>[Collection]</c>：迁移的串行锁是**进程级**的，与其它测试类并行跑会互相"撞锁"，
/// 让本该成功的用例莫名收到"已有迁移正在进行"。
/// </para>
/// </remarks>
[Collection(SessionMigrationCollection.Name)]
public sealed class SessionMigrationStoreTests : IAsyncLifetime
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private const string Legacy = "qq:p1001";
    private const string Target = "qqbot:pOPENID0001";

    /// <summary>快照的表 + 排序键（按主键排序，避免 rowid 变化影响比对）。</summary>
    private static readonly (string Table, string OrderBy)[] SnapshotTables =
    [
        ("Messages", "Id"),
        ("Sessions", "SessionId"),
        ("MessageEmbeddings", "MessageId"),
        ("SessionSummaries", "SessionId"),
        ("SessionPersonas", "SessionId"),
        ("CallMetrics", "Id"),
        ("TurnLogs", "Id"),
        ("ScheduleTasks", "Id"),
        ("ToolCalls", "Id"),
        ("Notices", "Id"),
    ];

    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly SqliteDatabase _db;
    private readonly SqliteSessionMigrationStore _store;

    public SessionMigrationStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-migrate-{Guid.NewGuid():N}.db");
        _connectionString = $"Data Source={_dbPath}";
        _db = new SqliteDatabase(_connectionString, Logger);
        _store = new SqliteSessionMigrationStore(_db);
    }

    public async Task InitializeAsync()
    {
        await new DatabaseInitializer(_connectionString, Logger).InitializeAsync();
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

    // ─────────────────────────── ① 前缀守卫 ───────────────────────────

    [Fact]
    public async Task MigrateAsync_GroupSource_IsRejectedWithReadableReason()
    {
        // 群聊迁移已取消：官方平台没有"群号 ↔ group_openid"映射，目标只能靠人猜
        var ex = await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.MigrateAsync("qq:g2002", Target));

        Assert.Contains("群聊会话不迁移", ex.Message, StringComparison.Ordinal);
        Assert.Contains("跨会话检索", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrateAsync_GroupTarget_IsRejected()
    {
        var ex = await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.MigrateAsync(Legacy, "qqbot:gOPENID"));

        Assert.Contains("群聊会话不迁移", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrateAsync_NonLegacySource_IsRejected()
    {
        var ex = await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.MigrateAsync("douyin:p888", Target));

        Assert.Contains("qq:…", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrateAsync_NonOfficialTarget_IsRejected()
    {
        var ex = await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.MigrateAsync(Legacy, "qq:p2002"));

        Assert.Contains("qqbot:", ex.Message, StringComparison.Ordinal);
    }

    // ─────────────────────────── ② 目标不存在 ───────────────────────────

    [Fact]
    public async Task MigrateAsync_MissingTarget_IsRejected()
    {
        await SeedLegacyAsync();

        var ex = await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.MigrateAsync(Legacy, "qqbot:pNOBODY"));

        Assert.Contains("不存在", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreviewAsync_MissingTarget_IsRejected()
    {
        await SeedLegacyAsync();

        await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.PreviewAsync(Legacy, "qqbot:pNOBODY"));
    }

    // ─────────────────────────── ③ 正常迁移 ───────────────────────────

    [Fact]
    public async Task MigrateAsync_MovesEveryTable_AndDropsLegacySessionRow()
    {
        await SeedLegacyAsync();
        await SeedTargetSessionsRowAsync();

        var result = await _store.MigrateAsync(Legacy, Target);

        Assert.StartsWith("mig-", result.MigrationId, StringComparison.Ordinal);
        Assert.Equal(Legacy, result.FromSessionId);
        Assert.Equal(Target, result.ToSessionId);

        // 旧会话：10 张表全空
        foreach (var (table, _) in SnapshotTables)
        {
            Assert.Equal(0, await CountAsync(table, Legacy));
        }

        // 新会话：数据到位
        Assert.Equal(2, await CountAsync("Messages", Target));
        Assert.Equal(2, await CountAsync("MessageEmbeddings", Target));
        Assert.Equal(1, await CountAsync("Notices", Target));
        Assert.Equal(1, await CountAsync("ScheduleTasks", Target));
        Assert.Equal(1, await CountAsync("CallMetrics", Target));
        Assert.Equal(1, await CountAsync("TurnLogs", Target));
        Assert.Equal(1, await CountAsync("ToolCalls", Target));

        // Sessions：旧行合并后删除，只剩目标那一行
        Assert.Equal(0, await CountAsync("Sessions", Legacy));
        Assert.Equal(1, await CountAsync("Sessions", Target));
    }

    // ─────────────────────────── ④ 人设冲突 ───────────────────────────

    [Fact]
    public async Task MigrateAsync_PersonaConflict_KeepsTargetPersona()
    {
        await SeedLegacyAsync();
        await SeedTargetSessionsRowAsync();

        // 两边都有人设：冲突时以目标为准
        await ExecAsync(
            "INSERT INTO SessionPersonas (SessionId, Name, Content, UpdatedAtMs) VALUES (@sid, @name, @content, @at);",
            ("@sid", Legacy), ("@name", "旧"), ("@content", "旧人设内容"), ("@at", 1_000));
        await ExecAsync(
            "INSERT INTO SessionPersonas (SessionId, Name, Content, UpdatedAtMs) VALUES (@sid, @name, @content, @at);",
            ("@sid", Target), ("@name", "新"), ("@content", "新人设内容"), ("@at", 2_000));

        var result = await _store.MigrateAsync(Legacy, Target);

        Assert.Contains(result.Warnings, w => w.Contains("人设冲突", StringComparison.Ordinal));

        var persona = await ReadScalarAsync(
            "SELECT Name || '/' || Content FROM SessionPersonas WHERE SessionId = @sid;", ("@sid", Target));

        Assert.Equal("新/新人设内容", persona);
        Assert.Equal(0, await CountAsync("SessionPersonas", Legacy));
    }

    // ─────────────────────────── ⑤ 回滚 == 迁移前 ───────────────────────────

    [Fact]
    public async Task RevertAsync_RestoresEveryTableRowForRow()
    {
        // 覆盖三种"会丢行"的冲突：Sessions 合并、摘要冲突、人设冲突
        await SeedLegacyAsync();
        await SeedTargetSessionsRowAsync();
        await ExecAsync(
            "INSERT INTO SessionSummaries (SessionId, Summary, CoversUpToId, UpdatedAtMs) VALUES (@sid, @text, 7, 100);",
            ("@sid", Legacy), ("@text", "旧摘要"));
        await ExecAsync(
            "INSERT INTO SessionSummaries (SessionId, Summary, CoversUpToId, UpdatedAtMs) VALUES (@sid, @text, 9, 200);",
            ("@sid", Target), ("@text", "新摘要"));
        await ExecAsync(
            "INSERT INTO SessionPersonas (SessionId, Name, Content, UpdatedAtMs) VALUES (@sid, @name, @content, 100);",
            ("@sid", Legacy), ("@name", "旧"), ("@content", "旧人设"));
        await ExecAsync(
            "INSERT INTO SessionPersonas (SessionId, Name, Content, UpdatedAtMs) VALUES (@sid, @name, @content, 200);",
            ("@sid", Target), ("@name", "新"), ("@content", "新人设"));

        var before = await SnapshotAsync();

        var migrated = await _store.MigrateAsync(Legacy, Target);
        await _store.RevertAsync(migrated.MigrationId);

        var after = await SnapshotAsync();

        Assert.Equal(before, after);

        // 顺带把"确实迁过"钉住：否则两条空快照也可能相等
        Assert.Contains(migrated.Tables, t => t.Rows > 0);
    }

    [Fact]
    public async Task RevertAsync_DoesNotMoveRowsCreatedAfterMigration()
    {
        await SeedLegacyAsync();
        await SeedTargetSessionsRowAsync();

        var migrated = await _store.MigrateAsync(Legacy, Target);

        // 迁移之后，目标会话自己又收到一条消息 —— 回滚不该把它搬回旧会话
        await ExecAsync(
            """
            INSERT INTO Messages (
                Platform, SessionId, ChatType, ChatId, SenderUserId, SenderIsFriend,
                PlainText, SegmentsJson, SentAtMs, ReceivedAtMs
            ) VALUES ('qqbot', @sid, 0, 'OPENID0001', 'OPENID0001', 1, '迁移后的新消息', '[]', 9, 9);
            """,
            ("@sid", Target));

        await _store.RevertAsync(migrated.MigrationId);

        Assert.Equal(2, await CountAsync("Messages", Legacy));
        Assert.Equal(1, await CountAsync("Messages", Target));

        var text = await ReadScalarAsync(
            "SELECT PlainText FROM Messages WHERE SessionId = @sid;", ("@sid", Target));

        Assert.Equal("迁移后的新消息", text);
    }

    [Fact]
    public async Task RevertAsync_TwiceOrUnknown_IsRejected()
    {
        await SeedLegacyAsync();
        await SeedTargetSessionsRowAsync();

        var migrated = await _store.MigrateAsync(Legacy, Target);
        await _store.RevertAsync(migrated.MigrationId);

        var twice = await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.RevertAsync(migrated.MigrationId));
        Assert.Contains("已", twice.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.RevertAsync("mig-not-exist"));
    }

    // ─────────────────────────── ⑥ 预览 == 实际 ───────────────────────────

    [Fact]
    public async Task PreviewAsync_CountsMatchActualMigration()
    {
        await SeedLegacyAsync();
        await SeedTargetSessionsRowAsync();

        var preview = await _store.PreviewAsync(Legacy, Target);
        var migrated = await _store.MigrateAsync(Legacy, Target);

        Assert.Equal(
            preview.Tables.Select(t => (t.Name, t.Rows)),
            migrated.Tables.Select(t => (t.Name, t.Rows)));

        // 预览确实数到了东西（全 0 的话上面那条对比就没有意义）
        Assert.Contains(migrated.Tables, t => t.Name == "Messages" && t.Rows == 2);
        Assert.Contains(migrated.Tables, t => t.Name == "Sessions" && t.Rows == 1);
    }

    [Fact]
    public async Task PreviewAsync_DoesNotChangeAnything()
    {
        await SeedLegacyAsync();
        await SeedTargetSessionsRowAsync();

        var before = await SnapshotAsync();
        await _store.PreviewAsync(Legacy, Target);
        var after = await SnapshotAsync();

        Assert.Equal(before, after);
    }

    // ─────────────────────────── ⑦ 串行锁 ───────────────────────────

    [Fact]
    public async Task MigrateAsync_WhileAnotherIsRunning_IsRejected()
    {
        await SeedLegacyAsync();
        await SeedTargetSessionsRowAsync();

        // 怎么把"第一次迁移"稳定地钉在半路：
        // ① Microsoft.Data.Sqlite 的异步方法其实是**同步执行**的（OpenAsync / ExecuteNonQueryAsync
        //    都立刻完成），所以同一线程里连调两次永远串行，"并发"必须靠真实线程；
        // ② 光靠线程也不可靠 —— 迁移只要几毫秒，第二次调用可能赶上它已经结束。
        //    ⇒ 我们自己开一条连接抢住 SQLite 写锁（BEGIN IMMEDIATE），
        //    第一次迁移会卡在它的第一条写语句上（驱动默认 CommandTimeout 30 s 会重试），
        //    这段时间里迁移锁确实被持有 —— 这才是要验的场景。
        await using var blocker = new SqliteConnection(_connectionString);
        await blocker.OpenAsync();
        await using var hold = blocker.BeginTransaction(deferred: false);

        var first = Task.Run(() => _store.MigrateAsync(Legacy, Target));

        // 等第一次迁移走到"被写锁挡住"的位置（它在此期间一直持有迁移锁，不可能提前结束）
        await Task.Delay(TimeSpan.FromMilliseconds(250));

        var second = await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.MigrateAsync("qq:p2002", "qqbot:pOPENID0002"));

        Assert.Contains("已有会话迁移正在进行", second.Message, StringComparison.Ordinal);

        // 放掉写锁，让第一次把活干完（同时证明"拒绝"没有把库里搞脏）
        await hold.RollbackAsync();
        var migrated = await first;

        Assert.Equal(Legacy, migrated.FromSessionId);
        Assert.Equal(2, await CountAsync("Messages", Target));
    }

    // ─────────────────────────── 自动路径：允许创建目标 ───────────────────────────

    [Fact]
    public async Task MigrateAsync_AutoPath_CreatesTargetSession_AndRevertDeletesIt()
    {
        await SeedLegacyAsync();

        // 目标在库里完全不存在 —— 只有自动路径（createTargetSession: true）才允许
        Assert.False(await _store.SessionExistsAsync(Target));

        var migrated = await _store.MigrateAsync(Legacy, Target, createTargetSession: true);

        Assert.True(await _store.SessionExistsAsync(Target));
        Assert.Equal(1, await CountAsync("Sessions", Target));
        Assert.Contains(migrated.Warnings, w => w.Contains("已创建 Sessions 行", StringComparison.Ordinal));

        await _store.RevertAsync(migrated.MigrationId);

        // 回滚必须把"迁移时造出来的目标行"一起收掉，否则库里多一个空会话
        Assert.False(await _store.SessionExistsAsync(Target));
        Assert.Equal(2, await CountAsync("Messages", Legacy));
    }

    [Fact]
    public async Task MigrateAsync_EmptySource_IsRejected()
    {
        await SeedTargetSessionsRowAsync();

        var ex = await Assert.ThrowsAsync<SessionMigrationException>(
            () => _store.MigrateAsync("qq:p9999", Target));

        Assert.Contains("没有任何数据", ex.Message, StringComparison.Ordinal);
    }

    // ─────────────────────────── 造数 ───────────────────────────

    [Fact]
    public async Task 定时任务的投递目标跟着会话一起搬_回滚也一起回来()
    {
        // 2026-12-13 真机部署发现：执行器发消息读的是行里的 Platform / ChatId，
        // SessionId 是**算出来的** —— 只改 SessionId 会让任务"看得见、发不出去"。
        await SeedLegacyAsync();

        // createTargetSession: 这条用例只关心投递目标改写，不关心目标会话怎么来的
        var result = await _store.MigrateAsync(Legacy, Target, createTargetSession: true);


        // 迁移后：会话与投递目标都指向官方平台
        Assert.Equal(
            "qqbot|OPENID0001",
            await ReadScalarAsync(
                "SELECT Platform || '|' || ChatId FROM ScheduleTasks WHERE SessionId = @sid;",
                ("@sid", Target)));

        // 回滚后：两样都回到旧值
        await _store.RevertAsync(result.MigrationId!);
        Assert.Equal(
            "qq|1001",
            await ReadScalarAsync(
                "SELECT Platform || '|' || ChatId FROM ScheduleTasks WHERE SessionId = @sid;",
                ("@sid", Legacy)));
    }
    private async Task SeedLegacyAsync()
    {
        await ExecAsync(
            """
            INSERT INTO Messages (
                Platform, SessionId, ChatType, ChatId, MessageId, SenderUserId, SenderIsFriend,
                PlainText, SegmentsJson, SentAtMs, ReceivedAtMs
            ) VALUES ('qq', @sid, 0, '1001', 'm1', '1001', 1, '第一句', '[]', 1, 1),
                     ('qq', @sid, 0, '1001', 'm2', '1001', 1, '第二句', '[]', 2, 2);
            """,
            ("@sid", Legacy));

        await ExecAsync(
            """
            INSERT INTO MessageEmbeddings (MessageId, SessionId, Vector, Dimension, ModelVersion, CreatedAtMs)
            SELECT Id, @sid, X'00000000', 1, 'test', 1 FROM Messages WHERE SessionId = @sid;
            """,
            ("@sid", Legacy));

        await ExecAsync(
            """
            INSERT INTO CallMetrics (SessionId, Kind, ElapsedMs, CreatedAtMs)
            VALUES (@sid, 'llm', 1.5, 1);
            """,
            ("@sid", Legacy));

        await ExecAsync(
            """
            INSERT INTO TurnLogs (SessionId, StartedAtMs, EndedAtMs, EndReason)
            VALUES (@sid, 1, 2, 'idle');
            """,
            ("@sid", Legacy));

        await ExecAsync(
            """
            INSERT INTO ScheduleTasks (
                SessionId, Platform, ChatType, ChatId, Content, RepeatKind,
                IntervalMinutes, NextRunAtMs, CreatedAtMs, CreatedBy, Status
            ) VALUES (@sid, 'qq', 0, '1001', '提醒', 0, 0, 10, 1, '1001', 0);
            """,
            ("@sid", Legacy));

        await ExecAsync(
            "INSERT INTO ToolCalls (Kind, Unit, Amount, SessionId, AtMs) VALUES ('ocr', 'page', 1, @sid, 1);",
            ("@sid", Legacy));

        await ExecAsync(
            """
            INSERT INTO Notices (
                SessionId, Platform, ChatType, ChatId, NoticeType, RawType, OccurredAtMs
            ) VALUES (@sid, 'qq', 0, '1001', 1, 'poke', 1);
            """,
            ("@sid", Legacy));

        // Sessions 那一行：真实的库**从来没人写**，但迁移语义要求它能合并
        await SeedSessionsRowAsync(Legacy, platform: "qq", chatId: "1001", createdAtMs: 100, lastActiveAtMs: 900);
    }

    private Task SeedTargetSessionsRowAsync() =>
        SeedSessionsRowAsync(Target, platform: "qqbot", chatId: "OPENID0001", createdAtMs: 500, lastActiveAtMs: 600);

    private Task SeedSessionsRowAsync(
        string sessionId, string platform, string chatId, long createdAtMs, long lastActiveAtMs) =>
        ExecAsync(
            """
            INSERT INTO Sessions (SessionId, Platform, ChatType, ChatId, CreatedAtMs, LastActiveAtMs)
            VALUES (@sid, @platform, 0, @chatId, @created, @active);
            """,
            ("@sid", sessionId),
            ("@platform", platform),
            ("@chatId", chatId),
            ("@created", createdAtMs),
            ("@active", lastActiveAtMs));

    // ─────────────────────────── 断言辅助 ───────────────────────────

    private Task<int> CountAsync(string table, string sessionId) =>
        ReadIntAsync($"SELECT COUNT(*) FROM {table} WHERE SessionId = @sid;", ("@sid", sessionId));

    private async Task<int> ReadIntAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        var raw = await ReadScalarAsync(sql, parameters).ConfigureAwait(false);
        return int.Parse(raw ?? "0", CultureInfo.InvariantCulture);
    }

    private Task<string?> ReadScalarAsync(string sql, params (string Name, object? Value)[] parameters) =>
        _db.ReadAsync<string?>(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is null or DBNull ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
        });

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

    /// <summary>把 10 张表逐行拍成文本快照（回滚前后的比对靠它）。</summary>
    private async Task<IReadOnlyList<string>> SnapshotAsync()
    {
        var lines = new List<string>();

        foreach (var (table, orderBy) in SnapshotTables)
        {
            lines.Add($"== {table}");

            var rows = await _db.ReadAsync<List<string>>(async (conn, ct) =>
            {
                var collected = new List<string>();

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT * FROM {table} ORDER BY {orderBy};";

                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var cells = new List<string>(reader.FieldCount);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        cells.Add(reader.IsDBNull(i)
                            ? "<null>"
                            : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? string.Empty);
                    }

                    collected.Add(string.Join(" | ", cells));
                }

                return collected;
            }).ConfigureAwait(false);

            lines.AddRange(rows);
        }

        return lines;
    }
}
