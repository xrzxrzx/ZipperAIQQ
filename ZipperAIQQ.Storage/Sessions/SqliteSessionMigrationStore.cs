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
public sealed class SqliteSessionMigrationStore : ISessionMigrationStore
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

    // ─────────────────────────── 守卫 ───────────────────────────

    /// <summary>
    /// 前置校验：只允许「旧私聊 → 官方私聊」。
    /// </summary>
    /// <remarks>
    /// 群聊那半条路**已经取消**（2026-12-12 用户决定）：官方平台没有"群号 ↔ group_openid"的映射，
    /// 目标只能靠人猜，猜错的代价是把两段无关的历史搅在一起。所以这里明确拒绝，
    /// 并且把"历史仍然查得到"写进文案 —— 否则用户会以为群历史被删了。
    /// </remarks>
    private static (string Source, string Target) EnsureGuards(string from, string to)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            throw new SessionMigrationException("from / to 都不能为空。");
        }

        var source = from.Trim();
        var target = to.Trim();

        if (!source.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new SessionMigrationException(
                $"from 必须是 NapCat 时代的旧会话 ID（qq:…），收到：{source}");
        }

        if (IsGroupSessionId(source))
        {
            throw new SessionMigrationException(
                $"群聊会话不迁移（{source}）：官方平台没有群号与 group_openid 的映射，无法确定目标群。" +
                "群聊历史仍留在库里，用跨会话检索（search_other_sessions）照样查得到。");
        }

        if (!source.StartsWith(LegacyPrefix + PrivateMarker, StringComparison.OrdinalIgnoreCase))
        {
            throw new SessionMigrationException(
                $"from 必须是私聊会话（qq:p<QQ号>），收到：{source}");
        }

        if (!target.StartsWith(OfficialPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new SessionMigrationException(
                $"to 必须是 QQ 官方平台的会话 ID（qqbot:…），收到：{target}");
        }

        if (IsGroupSessionId(target))
        {
            throw new SessionMigrationException(
                $"群聊会话不迁移（{target}）：本轮只迁私聊，群聊历史改用跨会话检索查看。");
        }

        if (!target.StartsWith(OfficialPrefix + PrivateMarker, StringComparison.OrdinalIgnoreCase))
        {
            throw new SessionMigrationException(
                $"to 必须是官方平台的私聊会话（qqbot:p<openid>），收到：{target}");
        }

        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
        {
            throw new SessionMigrationException("from 与 to 相同，没有可迁移的内容。");
        }

        if (source.Length <= LegacyPrefix.Length + 1 || target.Length <= OfficialPrefix.Length + 1)
        {
            throw new SessionMigrationException(
                $"会话 ID 缺少账号段：from={source}，to={target}");
        }

        return (source, target);
    }

    private static bool IsGroupSessionId(string sessionId)
    {
        var colon = sessionId.IndexOf(':');
        if (colon < 0 || colon >= sessionId.Length - 1)
        {
            return false;
        }

        return sessionId[colon + 1] == GroupMarker[0];
    }

    // ─────────────────────────── 统计与提示 ───────────────────────────

    private static async Task<IReadOnlyList<SessionMigrationTableRows>> CountAsync(
        SqliteConnection conn, SqliteTransaction? tx, string sessionId, CancellationToken ct)
    {
        var list = new List<SessionMigrationTableRows>(AllTables.Length);

        foreach (var table in AllTables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE SessionId = @sid;";
            cmd.Parameters.AddWithValue("@sid", sessionId);

            var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            list.Add(new SessionMigrationTableRows(
                table, Convert.ToInt32(value, CultureInfo.InvariantCulture)));
        }

        return list;
    }

    private static async Task<List<string>> BuildWarningsAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string source,
        string target,
        IReadOnlyList<SessionMigrationTableRows> counts,
        CancellationToken ct)
    {
        var warnings = new List<string>();

        int Rows(string table) => counts.First(c => c.Name == table).Rows;

        if (counts.All(c => c.Rows == 0))
        {
            warnings.Add($"源会话 {source} 在库里没有任何数据，迁移是空操作。");
        }

        var fromSession = await ReadRowJsonAsync(conn, tx, "Sessions", source, ct).ConfigureAwait(false);
        var toSession = await ReadRowJsonAsync(conn, tx, "Sessions", target, ct).ConfigureAwait(false);

        if (fromSession is not null && toSession is not null)
        {
            warnings.Add(
                "Sessions 两边都有行：合并到目标（人设 / 回复模式以目标为准，缺的用旧值补；" +
                "创建时间取较早值，最后活跃时间取较晚值），旧行迁移后删除。");
        }

        if (Rows("SessionPersonas") > 0
            && await ReadRowJsonAsync(conn, tx, "SessionPersonas", target, ct).ConfigureAwait(false) is not null)
        {
            warnings.Add(
                "人设冲突：目标会话已有人设，迁移后**以目标为准**，旧人设丢弃（已记备份，可用 revertSessionMigration 还原）。");
        }

        if (Rows("SessionSummaries") > 0
            && await ReadRowJsonAsync(conn, tx, "SessionSummaries", target, ct).ConfigureAwait(false) is not null)
        {
            warnings.Add(
                "摘要冲突：目标会话已有会话摘要，迁移后**以目标为准**，旧摘要丢弃（已记备份，可回滚）。");
        }

        if (Rows("Messages") > 0)
        {
            warnings.Add(
                "迁移只改写 SessionId 列：Messages / Notices 的 Platform、ChatId 仍是旧值，" +
                "按平台过滤的跨会话检索仍会把这段历史算作旧平台。");
        }

        if (Rows("ScheduleTasks") > 0)
        {
            // 2026-12-13 起投递目标会一起改写，这条提示从"警告"降级为"告知"：
            warnings.Add(
                "这些定时任务的投递目标（Platform / ChatId）会跟着改写到目标会话，" +
                "迁移后照常在原时间点触发；如果其中有你不想再跑的，请在客户端删掉它们。");
        }

        return warnings;
    }

    // ─────────────────────────── 备份 ───────────────────────────

    private static async Task BackupAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string migrationId,
        string source,
        string target,
        long atMs,
        CancellationToken ct)
    {
        // ① 7 张纯改名的表：逐行记主键（回滚要精确定位，否则会把目标会话自己的数据搬走）
        foreach (var (table, keyColumn) in RenameTables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                INSERT INTO SessionMigrationBackups (
                    MigrationId, TableName, RowKey, FromSessionId, AtMs, PayloadJson
                )
                SELECT @id, @table, CAST({keyColumn} AS TEXT), SessionId, @at, NULL
                FROM {table}
                WHERE SessionId = @from;
                """;
            cmd.Parameters.AddWithValue("@id", migrationId);
            cmd.Parameters.AddWithValue("@table", table);
            cmd.Parameters.AddWithValue("@at", atMs);
            cmd.Parameters.AddWithValue("@from", source);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // ② 3 张会丢行的表：整行 JSON 都留下。**两个会话各记一行**（不存在就记 NULL）——
        //    回滚时"迁移前没有这行"与"迁移前是这一行"必须能分开，否则目标行既可能删错也可能留错。
        foreach (var table in ExactRestoreTables)
        {
            foreach (var key in new[] { source, target })
            {
                var payload = await ReadRowJsonAsync(conn, tx, table, key, ct).ConfigureAwait(false);

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO SessionMigrationBackups (
                        MigrationId, TableName, RowKey, FromSessionId, AtMs, PayloadJson
                    ) VALUES (@id, @table, @key, @from, @at, @payload);
                    """;
                cmd.Parameters.AddWithValue("@id", migrationId);
                cmd.Parameters.AddWithValue("@table", table);
                cmd.Parameters.AddWithValue("@key", key);
                cmd.Parameters.AddWithValue("@from", source);
                cmd.Parameters.AddWithValue("@at", atMs);
                cmd.Parameters.AddWithValue("@payload", (object?)payload ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    // ─────────────────────────── 改写 ───────────────────────────

    /// <summary>
    /// <c>Sessions</c>：两边都有一行时**合并**（目标的配置优先，缺的用旧值补），然后删旧行。
    /// </summary>
    private static async Task MigrateSessionRowAsync(
        SqliteConnection conn, SqliteTransaction tx, string source, string target, CancellationToken ct)
    {
        var fromRow = await ReadSessionRowAsync(conn, tx, source, ct).ConfigureAwait(false);
        if (fromRow is null)
        {
            return;
        }

        var toRow = await ReadSessionRowAsync(conn, tx, target, ct).ConfigureAwait(false);

        if (toRow is null)
        {
            await using var rename = conn.CreateCommand();
            rename.Transaction = tx;
            rename.CommandText = "UPDATE Sessions SET SessionId = @to WHERE SessionId = @from;";
            rename.Parameters.AddWithValue("@to", target);
            rename.Parameters.AddWithValue("@from", source);
            await rename.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return;
        }

        await using (var merge = conn.CreateCommand())
        {
            merge.Transaction = tx;
            merge.CommandText = """
                UPDATE Sessions
                SET PersonaId      = COALESCE(PersonaId, @personaId),
                    ReplyMode      = COALESCE(ReplyMode, @replyMode),
                    CreatedAtMs    = MIN(CreatedAtMs, @createdAtMs),
                    LastActiveAtMs = MAX(LastActiveAtMs, @lastActiveAtMs)
                WHERE SessionId = @to;
                """;
            merge.Parameters.AddWithValue("@personaId", (object?)fromRow.PersonaId ?? DBNull.Value);
            merge.Parameters.AddWithValue("@replyMode", (object?)fromRow.ReplyMode ?? DBNull.Value);
            merge.Parameters.AddWithValue("@createdAtMs", fromRow.CreatedAtMs);
            merge.Parameters.AddWithValue("@lastActiveAtMs", fromRow.LastActiveAtMs);
            merge.Parameters.AddWithValue("@to", target);
            await merge.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var drop = conn.CreateCommand();
        drop.Transaction = tx;
        drop.CommandText = "DELETE FROM Sessions WHERE SessionId = @from;";
        drop.Parameters.AddWithValue("@from", source);
        await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>SessionSummaries</c> / <c>SessionPersonas</c>：主键就是 <c>SessionId</c>，
    /// 目标已有行时**以目标为准**（旧行丢弃并记进备份），否则直接改名。
    /// </summary>
    private static async Task MigrateKeyedRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string source,
        string target,
        CancellationToken ct)
    {
        var fromRow = await ReadRowJsonAsync(conn, tx, table, source, ct).ConfigureAwait(false);
        if (fromRow is null)
        {
            return;
        }

        var toRow = await ReadRowJsonAsync(conn, tx, table, target, ct).ConfigureAwait(false);

        if (toRow is null)
        {
            await using var rename = conn.CreateCommand();
            rename.Transaction = tx;
            rename.CommandText = $"UPDATE {table} SET SessionId = @to WHERE SessionId = @from;";
            rename.Parameters.AddWithValue("@to", target);
            rename.Parameters.AddWithValue("@from", source);
            await rename.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return;
        }

        await using var drop = conn.CreateCommand();
        drop.Transaction = tx;
        drop.CommandText = $"DELETE FROM {table} WHERE SessionId = @from;";
        drop.Parameters.AddWithValue("@from", source);
        await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task CreateSessionRowAsync(
        SqliteConnection conn, SqliteTransaction tx, string sessionId, long atMs, CancellationToken ct)
    {
        var (platform, isGroup, chatId) = ParseSessionId(sessionId);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO Sessions (
                SessionId, Platform, ChatType, ChatId, PersonaId, ReplyMode, CreatedAtMs, LastActiveAtMs
            ) VALUES (@sid, @platform, @chatType, @chatId, NULL, NULL, @at, @at)
            ON CONFLICT(SessionId) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("@sid", sessionId);
        cmd.Parameters.AddWithValue("@platform", platform);
        cmd.Parameters.AddWithValue("@chatType", isGroup ? 1 : 0);
        cmd.Parameters.AddWithValue("@chatId", chatId);
        cmd.Parameters.AddWithValue("@at", atMs);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 把 <c>platform:p&lt;id&gt;</c> / <c>platform:g&lt;id&gt;</c> 拆成平台与目标 id。
    /// </summary>
    /// <remarks>
    /// 只认这两种形状：本项目里会话 ID 的拼法只有这一处（`ChatRef.SessionId`），
    /// 拆不出来就说明调用方给的不是会话 ID —— 那时**什么也不改**，比猜一个值安全。
    /// </remarks>
    private static (string Platform, string TargetId)? TrySplitSession(string sessionId)
    {
        var colon = sessionId.IndexOf(':');
        if (colon <= 0 || colon + 2 >= sessionId.Length)
        {
            return null;
        }

        var platform = sessionId[..colon];
        var rest = sessionId[(colon + 1)..];
        if (rest[0] is not ('p' or 'g'))
        {
            return null;
        }

        var targetId = rest[1..];
        return targetId.Length == 0 ? null : (platform, targetId);
    }

    /// <summary>
    /// 定时任务的**投递目标**跟着会话一起搬（2026-12-13 真机部署发现）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 执行器发消息读的是行里的 <c>Platform</c> / <c>ChatId</c>，<c>SessionId</c> 是**算出来的**
    /// （<c>ChatRef.SessionId</c> 由这两列拼出）。所以只改 <c>SessionId</c> 的话，
    /// 任务会变成"看得见、发不出去" —— 到点就撞「没有平台 qq 的通道」。
    /// </para>
    /// <para>
    /// 改写的范围**只限这一批**：用迁移前的 (Platform, ChatId) 精确圈定，
    /// 不动目标会话自己原有的任务（它们本来就在正确的位置上）。
    /// </para>
    /// </remarks>
    private static async Task RetargetScheduleTasksAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string source,
        string target,
        CancellationToken ct)
    {
        if (TrySplitSession(source) is not { } from || TrySplitSession(target) is not { } to)
        {
            return;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE ScheduleTasks
            SET Platform = @newPlatform, ChatId = @newChatId
            WHERE SessionId = @to
              AND Platform = @oldPlatform
              AND ChatId = @oldChatId;
            """;
        cmd.Parameters.AddWithValue("@newPlatform", to.Platform);
        cmd.Parameters.AddWithValue("@newChatId", to.TargetId);
        cmd.Parameters.AddWithValue("@to", target);
        cmd.Parameters.AddWithValue("@oldPlatform", from.Platform);
        cmd.Parameters.AddWithValue("@oldChatId", from.TargetId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>回滚时把定时任务的投递目标改回旧会话（与 <see cref="RetargetScheduleTasksAsync"/> 对称）。</summary>
    private static async Task RestoreScheduleTargetsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string migrationId,
        string source,
        string target,
        CancellationToken ct)
    {
        if (TrySplitSession(source) is not { } from || TrySplitSession(target) is not { } to)
        {
            return;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // 只还原**这次迁移搬过来的**那些行（用备份里的 Id 集合圈定），
        // 目标会话迁移之后自己新增的定时任务不动。
        cmd.CommandText = """
            UPDATE ScheduleTasks
            SET Platform = @oldPlatform, ChatId = @oldChatId
            WHERE SessionId = @from
              AND Platform = @newPlatform
              AND ChatId = @newChatId
              AND CAST(Id AS TEXT) IN (
                  SELECT RowKey FROM SessionMigrationBackups
                  WHERE MigrationId = @id AND TableName = 'ScheduleTasks'
              );
            """;
        cmd.Parameters.AddWithValue("@oldPlatform", from.Platform);
        cmd.Parameters.AddWithValue("@oldChatId", from.TargetId);
        cmd.Parameters.AddWithValue("@newPlatform", to.Platform);
        cmd.Parameters.AddWithValue("@newChatId", to.TargetId);
        cmd.Parameters.AddWithValue("@from", source);
        cmd.Parameters.AddWithValue("@id", migrationId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // ─────────────────────────── 回滚 ───────────────────────────

    private static async Task<int> RevertRenamedRowsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string migrationId,
        string table,
        string source,
        string target,
        CancellationToken ct)
    {
        var (_, keyColumn) = RenameTables.First(r => r.Table == table);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            UPDATE {table}
            SET SessionId = @from
            WHERE SessionId = @to
              AND CAST({keyColumn} AS TEXT) IN (
                  SELECT RowKey FROM SessionMigrationBackups
                  WHERE MigrationId = @id AND TableName = @table
              );
            """;
        cmd.Parameters.AddWithValue("@from", source);
        cmd.Parameters.AddWithValue("@to", target);
        cmd.Parameters.AddWithValue("@id", migrationId);
        cmd.Parameters.AddWithValue("@table", table);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> RevertExactRowsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string migrationId,
        string table,
        string source,
        string target,
        CancellationToken ct)
    {
        var affected = 0;

        foreach (var key in new[] { source, target })
        {
            var payload = await ReadBackupPayloadAsync(conn, tx, migrationId, table, key, ct)
                .ConfigureAwait(false);

            if (!payload.Found)
            {
                // 备份里没有这行：说明这次迁移没动它，别碰
                continue;
            }

            affected += await RestoreExactRowAsync(conn, tx, table, key, payload.Json, ct)
                .ConfigureAwait(false);
        }

        return affected;
    }

    private static async Task<int> RestoreExactRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string key,
        string? payloadJson,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@sid", key);

        // 迁移前不存在 → 现在若在，就是这次迁移造出来的，删掉
        if (string.IsNullOrEmpty(payloadJson))
        {
            cmd.CommandText = $"DELETE FROM {table} WHERE SessionId = @sid;";
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        switch (table)
        {
            case "Sessions":
            {
                var row = JsonSerializer.Deserialize<SessionRowPayload>(payloadJson)
                    ?? throw new SessionMigrationException($"Sessions 备份内容无法解析（{key}）。");
                cmd.CommandText = """
                    INSERT INTO Sessions (
                        SessionId, Platform, ChatType, ChatId, PersonaId, ReplyMode,
                        CreatedAtMs, LastActiveAtMs
                    ) VALUES (@sid, @platform, @chatType, @chatId, @personaId, @replyMode,
                              @createdAtMs, @lastActiveAtMs)
                    ON CONFLICT(SessionId) DO UPDATE SET
                        Platform = excluded.Platform,
                        ChatType = excluded.ChatType,
                        ChatId = excluded.ChatId,
                        PersonaId = excluded.PersonaId,
                        ReplyMode = excluded.ReplyMode,
                        CreatedAtMs = excluded.CreatedAtMs,
                        LastActiveAtMs = excluded.LastActiveAtMs;
                    """;
                cmd.Parameters.AddWithValue("@platform", row.Platform);
                cmd.Parameters.AddWithValue("@chatType", row.ChatType);
                cmd.Parameters.AddWithValue("@chatId", row.ChatId);
                cmd.Parameters.AddWithValue("@personaId", (object?)row.PersonaId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@replyMode", (object?)row.ReplyMode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@createdAtMs", row.CreatedAtMs);
                cmd.Parameters.AddWithValue("@lastActiveAtMs", row.LastActiveAtMs);
                break;
            }

            case "SessionSummaries":
            {
                var row = JsonSerializer.Deserialize<SummaryRowPayload>(payloadJson)
                    ?? throw new SessionMigrationException($"SessionSummaries 备份内容无法解析（{key}）。");
                cmd.CommandText = """
                    INSERT INTO SessionSummaries (SessionId, Summary, CoversUpToId, UpdatedAtMs)
                    VALUES (@sid, @summary, @coversUpToId, @updatedAtMs)
                    ON CONFLICT(SessionId) DO UPDATE SET
                        Summary = excluded.Summary,
                        CoversUpToId = excluded.CoversUpToId,
                        UpdatedAtMs = excluded.UpdatedAtMs;
                    """;
                cmd.Parameters.AddWithValue("@summary", row.Summary);
                cmd.Parameters.AddWithValue("@coversUpToId", row.CoversUpToId);
                cmd.Parameters.AddWithValue("@updatedAtMs", row.UpdatedAtMs);
                break;
            }

            case "SessionPersonas":
            {
                var row = JsonSerializer.Deserialize<PersonaRowPayload>(payloadJson)
                    ?? throw new SessionMigrationException($"SessionPersonas 备份内容无法解析（{key}）。");
                cmd.CommandText = """
                    INSERT INTO SessionPersonas (SessionId, Name, Content, Enabled, UpdatedAtMs)
                    VALUES (@sid, @name, @content, @enabled, @updatedAtMs)
                    ON CONFLICT(SessionId) DO UPDATE SET
                        Name = excluded.Name,
                        Content = excluded.Content,
                        Enabled = excluded.Enabled,
                        UpdatedAtMs = excluded.UpdatedAtMs;
                    """;
                cmd.Parameters.AddWithValue("@name", row.Name);
                cmd.Parameters.AddWithValue("@content", row.Content);
                cmd.Parameters.AddWithValue("@enabled", row.Enabled);
                cmd.Parameters.AddWithValue("@updatedAtMs", row.UpdatedAtMs);
                break;
            }

            default:
                throw new SessionMigrationException($"未知的备份表：{table}");
        }

        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // ─────────────────────────── 读取辅助 ───────────────────────────

    private static async Task<bool> SessionExistsCoreAsync(
        SqliteConnection conn, SqliteTransaction? tx, string sessionId, CancellationToken ct)
    {
        // ⚠️ 不能只看 Sessions 表：它在当前代码里**从未被写入**（建表在 DatabaseInitializer，
        //    写入方不存在），只认它会让"目标存在"永远为假 ⇒ 人工迁移永远 400。
        //    所以判据是"这个会话在库里出现过"：Sessions 有行，或任意业务表有它的行。
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT " + string.Join(
            " OR ",
            AllTables.Select(table => $"EXISTS (SELECT 1 FROM {table} WHERE SessionId = @sid)")) + ";";
        cmd.Parameters.AddWithValue("@sid", sessionId);

        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<SessionRowPayload?> ReadSessionRowAsync(
        SqliteConnection conn, SqliteTransaction? tx, string sessionId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT SessionId, Platform, ChatType, ChatId, PersonaId, ReplyMode,
                   CreatedAtMs, LastActiveAtMs
            FROM Sessions WHERE SessionId = @sid;
            """;
        cmd.Parameters.AddWithValue("@sid", sessionId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new SessionRowPayload(
            SessionId: reader.GetString(0),
            Platform: reader.GetString(1),
            ChatType: reader.GetInt32(2),
            ChatId: reader.GetString(3),
            PersonaId: reader.IsDBNull(4) ? null : reader.GetString(4),
            ReplyMode: reader.IsDBNull(5) ? null : reader.GetString(5),
            CreatedAtMs: reader.GetInt64(6),
            LastActiveAtMs: reader.GetInt64(7));
    }

    /// <summary>读一行并序列化成整行 JSON（不存在返回 <c>null</c>）。</summary>
    private static async Task<string?> ReadRowJsonAsync(
        SqliteConnection conn, SqliteTransaction? tx, string table, string sessionId, CancellationToken ct)
    {
        switch (table)
        {
            case "Sessions":
                {
                    var row = await ReadSessionRowAsync(conn, tx, sessionId, ct).ConfigureAwait(false);
                    return row is null ? null : JsonSerializer.Serialize(row);
                }

            case "SessionSummaries":
                return await ReadScalarJsonAsync(
                    conn, tx,
                    "SELECT SessionId, Summary, CoversUpToId, UpdatedAtMs FROM SessionSummaries WHERE SessionId = @sid;",
                    sessionId,
                    reader => JsonSerializer.Serialize(new SummaryRowPayload(
                        SessionId: reader.GetString(0),
                        Summary: reader.GetString(1),
                        CoversUpToId: reader.GetInt64(2),
                        UpdatedAtMs: reader.GetInt64(3))),
                    ct).ConfigureAwait(false);

            case "SessionPersonas":
                return await ReadScalarJsonAsync(
                    conn, tx,
                    "SELECT SessionId, Name, Content, Enabled, UpdatedAtMs FROM SessionPersonas WHERE SessionId = @sid;",
                    sessionId,
                    reader => JsonSerializer.Serialize(new PersonaRowPayload(
                        SessionId: reader.GetString(0),
                        Name: reader.GetString(1),
                        Content: reader.GetString(2),
                        Enabled: reader.GetInt64(3),
                        UpdatedAtMs: reader.GetInt64(4))),
                    ct).ConfigureAwait(false);

            default:
                throw new SessionMigrationException($"未知的备份表：{table}");
        }
    }

    private static async Task<string?> ReadScalarJsonAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string sql,
        string sessionId,
        Func<SqliteDataReader, string> projector,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@sid", sessionId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return projector(reader);
    }

    private static async Task<(bool Found, string? Json)> ReadBackupPayloadAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string migrationId,
        string table,
        string rowKey,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT PayloadJson FROM SessionMigrationBackups
            WHERE MigrationId = @id AND TableName = @table AND RowKey = @key
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", migrationId);
        cmd.Parameters.AddWithValue("@table", table);
        cmd.Parameters.AddWithValue("@key", rowKey);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return (false, null);
        }

        return (true, reader.IsDBNull(0) ? null : reader.GetString(0));
    }

    private static async Task<(string Source, string Target, long AtMs, long? RevertedAtMs)>
        ReadRunAsync(SqliteConnection conn, SqliteTransaction? tx, string migrationId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT FromSessionId, ToSessionId, AtMs, RevertedAtMs
            FROM SessionMigrationRuns WHERE MigrationId = @id;
            """;
        cmd.Parameters.AddWithValue("@id", migrationId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new SessionMigrationException($"迁移记录 {migrationId} 不存在。");
        }

        return (
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3));
    }

    // ─────────────────────────── 杂项 ───────────────────────────

    private static (string Platform, bool IsGroup, string ChatId) ParseSessionId(string sessionId)
    {
        var colon = sessionId.IndexOf(':');
        if (colon <= 0 || colon >= sessionId.Length - 2)
        {
            throw new SessionMigrationException($"会话 ID 格式不对（应形如 platform:p账号）：{sessionId}");
        }

        var marker = sessionId[colon + 1];
        if (marker is not ('p' or 'g'))
        {
            throw new SessionMigrationException($"会话 ID 缺少私聊/群聊标记（p / g）：{sessionId}");
        }

        return (sessionId[..colon], marker == 'g', sessionId[(colon + 2)..]);
    }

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
