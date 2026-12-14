using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ZipperAIQQ.Storage.Sessions;

public sealed partial class SqliteSessionMigrationStore : ISessionMigrationStore
{
    // ─────────────────────────── 回滚 ───────────────────────────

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
}
