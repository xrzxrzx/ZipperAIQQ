using Microsoft.Data.Sqlite;

namespace ZipperAIQQ.Storage.Sessions;

public sealed partial class SqliteSessionMigrationStore : ISessionMigrationStore
{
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
}
