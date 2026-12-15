using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ZipperAIQQ.Storage.Sessions;

public sealed partial class SqliteSessionMigrationStore : ISessionMigrationStore
{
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
}
