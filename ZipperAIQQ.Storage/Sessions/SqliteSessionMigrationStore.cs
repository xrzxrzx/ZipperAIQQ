using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ZipperAIQQ.Storage.Database;

namespace ZipperAIQQ.Storage.Sessions;

/// <summary>
/// <see cref="ISessionMigrationStore"/> 的 SQLite 实现（表 <c>SessionMigrationRuns</c> /
/// <c>SessionMigrationBackups</c>，schema v23）。
/// </summary>
/// <remarks>
/// <para>
/// <b>一次迁移 = 一个事务</b>：10 张表要么全改，要么一行不动。半个会话迁过去是那种
/// "看起来有了、其实少了一半"的状态 —— 修起来比不迁还麻烦。
/// </para>
/// <para>
/// <b>全局串行（进程内）</b>：一把静态 <see cref="SemaphoreSlim"/>，并且是**非阻塞抢占** ——
/// 撞上正在跑的迁移就立刻拒绝（「已有迁移在进行」），不排队。排队会让客户端以为"点了没反应"，
/// 而迁移本来就只有几毫秒，值得等的是失败重试而不是排队。
/// </para>
/// <para>
/// <b>回滚只搬"这次搬过来的行"</b>：靠 <c>SessionMigrationBackups.RowKey</c> 精确定位。
/// 无差别把 <c>to</c> 下的行全搬回 <c>from</c>，会顺手把目标会话迁移之后自己收到的新消息
/// 一起搬走 —— 那是不可逆的数据错位，比"回滚失败"严重得多。
/// </para>
/// </remarks>
public sealed partial class SqliteSessionMigrationStore : ISessionMigrationStore
{
    /// <summary>源会话的平台前缀（NapCat 时代）。</summary>
    public const string LegacyPrefix = "qq:";

    /// <summary>目标会话的平台前缀（QQ 官方平台）。</summary>
    public const string OfficialPrefix = "qqbot:";

    /// <summary>群聊前缀：迁移**只做私聊**，群一律拒绝。</summary>
    private const string GroupMarker = "g";

    /// <summary>私聊前缀。</summary>
    private const string PrivateMarker = "p";

    /// <summary>
    /// 迁移涉及的 10 张表（顺序即契约里 <c>tables[]</c> 的顺序，别随手重排 —— 客户端可能按位置取值）。
    /// </summary>
    private static readonly string[] AllTables =
    [
        "Messages",
        "Sessions",
        "MessageEmbeddings",
        "SessionSummaries",
        "SessionPersonas",
        "CallMetrics",
        "TurnLogs",
        "ScheduleTasks",
        "ToolCalls",
        "Notices",
    ];

    /// <summary>
    /// 只改名、不丢行的 7 张表：<c>RowKey</c> = 该表主键（回滚时按主键集合精确搬回）。
    /// </summary>
    private static readonly (string Table, string KeyColumn)[] RenameTables =
    [
        ("Messages", "Id"),
        ("MessageEmbeddings", "MessageId"),
        ("CallMetrics", "Id"),
        ("TurnLogs", "Id"),
        ("ScheduleTasks", "Id"),
        ("ToolCalls", "Id"),
        ("Notices", "Id"),
    ];

    /// <summary>
    /// 迁移**会丢行**的 3 张表（主键就是 <c>SessionId</c>，两边都有一行时必有一行得走）：
    /// 逐行存整行 JSON，回滚时按内容原样重建。
    /// </summary>
    private static readonly string[] ExactRestoreTables =
    [
        "Sessions",
        "SessionSummaries",
        "SessionPersonas",
    ];

    private static readonly SemaphoreSlim MigrationGate = new(initialCount: 1, maxCount: 1);

    private readonly ISqliteDatabase _db;

    public SqliteSessionMigrationStore(ISqliteDatabase db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
    }

    /// <inheritdoc />
    public async Task<SessionMigrationPreview> PreviewAsync(
        string from, string to, CancellationToken ct = default)
    {
        var (source, target) = EnsureGuards(from, to);

        return await _db.ReadAsync(async (conn, token) =>
        {
            var counts = await CountAsync(conn, tx: null, source, token).ConfigureAwait(false);

            if (!await SessionExistsCoreAsync(conn, tx: null, target, token).ConfigureAwait(false))
            {
                throw new SessionMigrationException(
                    $"目标会话 {target} 在库里不存在：先在 QQ 官方平台用主人账号给它发一条私聊" +
                    "（会话落库后再迁移），或改用主人绑定后的自动迁移。");
            }

            var warnings = await BuildWarningsAsync(conn, tx: null, source, target, counts, token)
                .ConfigureAwait(false);

            return new SessionMigrationPreview(source, target, counts, warnings);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SessionMigrationResult> MigrateAsync(
        string from,
        string to,
        bool createTargetSession = false,
        CancellationToken ct = default)
    {
        var (source, target) = EnsureGuards(from, to);

        // 非阻塞抢占：撞上就跑不了的活，不要让它排队装死
        if (!await MigrationGate.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
        {
            throw new SessionMigrationException("已有会话迁移正在进行，请等它结束后再试。");
        }

        try
        {
            return await _db.WriteAsync(async (conn, token) =>
            {
                await using var tx = (SqliteTransaction)await conn
                    .BeginTransactionAsync(token).ConfigureAwait(false);

                var atMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var counts = await CountAsync(conn, tx, source, token).ConfigureAwait(false);

                if (counts.All(c => c.Rows == 0))
                {
                    throw new SessionMigrationException(
                        $"源会话 {source} 在库里没有任何数据，无需迁移。");
                }

                var targetExists = await SessionExistsCoreAsync(conn, tx, target, token)
                    .ConfigureAwait(false);

                if (!targetExists && !createTargetSession)
                {
                    throw new SessionMigrationException(
                        $"目标会话 {target} 在库里不存在：先在 QQ 官方平台用主人账号给它发一条私聊" +
                        "（会话落库后再迁移），或改用主人绑定后的自动迁移。");
                }

                var warnings = await BuildWarningsAsync(conn, tx, source, target, counts, token)
                    .ConfigureAwait(false);

                var migrationId = NewMigrationId();

                // ① 先留备份 —— 必须早于任何改写，否则"回滚"就成了猜谜
                await BackupAsync(conn, tx, migrationId, source, target, atMs, token).ConfigureAwait(false);

                // ② 自动路径允许创建目标会话行（人工路径在上面的守卫里已经挡掉了）
                if (!targetExists && createTargetSession)
                {
                    await CreateSessionRowAsync(conn, tx, target, atMs, token).ConfigureAwait(false);
                    warnings.Add($"目标会话 {target} 在库里不存在，已创建 Sessions 行（自动迁移路径）。");
                }

                // ③ 三张会丢行的表：合并 / 冲突处置规则在这里
                await MigrateSessionRowAsync(conn, tx, source, target, token).ConfigureAwait(false);
                await MigrateKeyedRowAsync(conn, tx, "SessionSummaries", source, target, token)
                    .ConfigureAwait(false);
                await MigrateKeyedRowAsync(conn, tx, "SessionPersonas", source, target, token)
                    .ConfigureAwait(false);

                // ④ 其余 7 张：纯改名
                foreach (var (table, _) in RenameTables)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = $"UPDATE {table} SET SessionId = @to WHERE SessionId = @from;";
                    cmd.Parameters.AddWithValue("@to", target);
                    cmd.Parameters.AddWithValue("@from", source);
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // ④b 定时任务要把**投递目标**一起改写（2026-12-13 真机部署发现）。
                //     执行器发消息读的是行里的 Platform / ChatId，而 SessionId 是**算出来的**
                //     （ChatRef.SessionId 由这两列拼出），所以只改 SessionId 的话，任务
                //     "看得见、发不出去" —— 到点就撞「没有平台 qq 的通道」，而且失败得很响。
                //     这里由**目标会话 ID** 反推 Platform / ChatId，不额外信一个可能过期的列。
                await RetargetScheduleTasksAsync(conn, tx, source, target, token).ConfigureAwait(false);

                // ⑤ 运行记录（回滚的入口）
                await using (var run = conn.CreateCommand())
                {
                    run.Transaction = tx;
                    run.CommandText = """
                        INSERT INTO SessionMigrationRuns (
                            MigrationId, FromSessionId, ToSessionId, AtMs, CountsJson, RevertedAtMs
                        ) VALUES (@id, @from, @to, @at, @counts, NULL);
                        """;
                    run.Parameters.AddWithValue("@id", migrationId);
                    run.Parameters.AddWithValue("@from", source);
                    run.Parameters.AddWithValue("@to", target);
                    run.Parameters.AddWithValue("@at", atMs);
                    run.Parameters.AddWithValue("@counts", SerializeCounts(counts));
                    await run.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await tx.CommitAsync(token).ConfigureAwait(false);

                return new SessionMigrationResult(migrationId, source, target, counts, warnings, atMs);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            MigrationGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<SessionMigrationResult> RevertAsync(
        string migrationId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(migrationId))
        {
            throw new SessionMigrationException("migrationId 不能为空。");
        }

        var id = migrationId.Trim();

        if (!await MigrationGate.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
        {
            throw new SessionMigrationException("已有会话迁移正在进行，请等它结束后再试。");
        }

        try
        {
            return await _db.WriteAsync(async (conn, token) =>
            {
                await using var tx = (SqliteTransaction)await conn
                    .BeginTransactionAsync(token).ConfigureAwait(false);

                var (source, target, _, revertedAtMs) =
                    await ReadRunAsync(conn, tx, id, token).ConfigureAwait(false);

                if (revertedAtMs is not null)
                {
                    throw new SessionMigrationException(
                        $"迁移 {id} 已于 {FormatUtc(revertedAtMs.Value)} 回滚过，不重复回滚。");
                }

                var counts = new List<SessionMigrationTableRows>(AllTables.Length);
                var warnings = new List<string>();

                // ① 7 张纯改名的表：按备份里的主键集合精确搬回
                foreach (var (table, _) in RenameTables)
                {
                    var restored = await RevertRenamedRowsAsync(conn, tx, id, table, source, target, token)
                        .ConfigureAwait(false);

                    counts.Add(new SessionMigrationTableRows(table, restored));
                }

                // ①b 定时任务的投递目标跟着改回旧会话（与迁移时的 RetargetScheduleTasksAsync 对称）。
                //     只在 ScheduleTasks 上做，且只动这次迁移搬过来的那些行。
                await RestoreScheduleTargetsAsync(conn, tx, id, source, target, token)
                    .ConfigureAwait(false);

                // ② 3 张会丢行的表：按备份里的整行内容原样重建（迁移前不存在的目标行要删掉）
                foreach (var table in ExactRestoreTables)
                {
                    var restored = await RevertExactRowsAsync(conn, tx, id, table, source, target, token)
                        .ConfigureAwait(false);

                    counts.Add(new SessionMigrationTableRows(table, restored));
                }

                var atMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                await using (var run = conn.CreateCommand())
                {
                    run.Transaction = tx;
                    run.CommandText =
                        "UPDATE SessionMigrationRuns SET RevertedAtMs = @at WHERE MigrationId = @id;";
                    run.Parameters.AddWithValue("@at", atMs);
                    run.Parameters.AddWithValue("@id", id);
                    await run.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await tx.CommitAsync(token).ConfigureAwait(false);

                // 出参顺序与迁移一致（客户端会把两份结果并排贴）
                counts = [.. counts.OrderBy(c => Array.IndexOf(AllTables, c.Name))];
                warnings.Add("已按备份回滚：只有这次迁移搬过来的行被还原，目标会话迁移之后自己产生的新数据保持不动。");

                return new SessionMigrationResult(id, source, target, counts, warnings, atMs);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            MigrationGate.Release();
        }
    }

    /// <inheritdoc />
    public Task<bool> SessionExistsAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var id = sessionId.Trim();

        return _db.ReadAsync(
            (conn, token) => SessionExistsCoreAsync(conn, tx: null, id, token), ct);
    }

    // ─────────────────────────── 杂项 ───────────────────────────

    private static string NewMigrationId() =>
        $"mig-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}";

    private static string SerializeCounts(IReadOnlyList<SessionMigrationTableRows> counts) =>
        JsonSerializer.Serialize(counts.ToDictionary(c => c.Name, c => c.Rows));

    private static string FormatUtc(long atMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(atMs)
            .ToOffset(TimeSpan.FromHours(8))
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "（北京时间）";

    private sealed record SessionRowPayload(
        string SessionId,
        string Platform,
        int ChatType,
        string ChatId,
        string? PersonaId,
        string? ReplyMode,
        long CreatedAtMs,
        long LastActiveAtMs);

    private sealed record SummaryRowPayload(
        string SessionId,
        string Summary,
        long CoversUpToId,
        long UpdatedAtMs);

    private sealed record PersonaRowPayload(
        string SessionId,
        string Name,
        string Content,
        long Enabled,
        long UpdatedAtMs);
}
