using Microsoft.Data.Sqlite;
using Serilog;

namespace ZipperAIQQ.Storage;

/// <summary>
/// 建表与 schema 版本管理。
/// </summary>
/// <remarks>
/// <para>
/// 用 <c>CREATE TABLE IF NOT EXISTS</c> + 版本号，而不是每次都 <c>DROP</c> 重建 ——
/// 消息是**用户的历史记录**，绝不能因为一次启动失败就没了。
/// </para>
/// <para>
/// M1 只有 v1。以后加表/加列时递增 <see cref="CurrentSchemaVersion"/> 并补迁移，
/// 迁移必须是**只增不改**的。
/// </para>
/// </remarks>
public sealed class DatabaseInitializer
{
    /// <summary>当前期望的 schema 版本。</summary>
    public const int CurrentSchemaVersion = 23;

    private readonly string _connectionString;
    private readonly ILogger _logger;

    public DatabaseInitializer(string connectionString, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(logger);

        _connectionString = connectionString;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        // WAL：读写不互相阻塞（群聊高频写入时必须）
        // busy_timeout：瞬时锁冲突时等待而不是直接抛
        // foreign_keys：现在没有外键，但以后加表需要它生效
        foreach (var pragma in Pragmas)
        {
            await ExecuteAsync(conn, pragma, ct).ConfigureAwait(false);
        }

        await ExecuteAsync(conn, MessagesTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, SessionsTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, EmbeddingsTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, SummariesTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, PersonasTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, CallMetricsTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, ScheduleTasksTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, ConfigTables, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, AiTables, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, RuntimeSettingsTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, NoticesTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, MailTables, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, AlertTables, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, BillingTables, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, ScheduleExecutionTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, TurnLogTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, DouyinWriteTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, ExpressSnapshotTable, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, SessionMigrationTables, ct).ConfigureAwait(false);
        await ExecuteAsync(conn, SchemaVersionTable, ct).ConfigureAwait(false);

        // ── 迁移（幂等）：v1 → v2 加 Direction 列（0=收到，1=发出）──
        // 用 try/catch 而不是查 PRAGMA：重复执行时报"duplicate column"忽略即可，
        // 这样迁移逻辑不需要额外维护版本状态表。
        try
        {
            await ExecuteAsync(conn, "ALTER TABLE Messages ADD COLUMN Direction INTEGER NOT NULL DEFAULT 0;", ct).ConfigureAwait(false);
            _logger.Information("已应用迁移：Messages.Direction");
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
            // 已迁移过
        }

        // ── v17：被名单拦下的消息也留档（H-5）──
        try
        {
            await ExecuteAsync(conn, "ALTER TABLE Messages ADD COLUMN Blocked INTEGER NOT NULL DEFAULT 0;", ct).ConfigureAwait(false);
            _logger.Information("已应用迁移：Messages.Blocked");
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
            // 已迁移过
        }

        // ── v11：缓存命中 token（问题记录 #4）──
        // 只增列：旧行 NULL 表示"当时没采集"，不等于 0 命中。
        try
        {
            await ExecuteAsync(conn, "ALTER TABLE CallMetrics ADD COLUMN CachedInputTokens INTEGER;", ct).ConfigureAwait(false);
            _logger.Information("已应用迁移：CallMetrics.CachedInputTokens");
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
            // 已迁移过
        }

        // 会话维度筛选要按 (SessionId, 时间) 查；旧库也要补上这个索引
        await ExecuteAsync(conn,
            "CREATE INDEX IF NOT EXISTS IX_CallMetrics_Session_Time ON CallMetrics (SessionId, CreatedAtMs);",
            ct).ConfigureAwait(false);

        // ── v12：会话人设「是否启用」（问题记录 #16）──
        // 旧数据默认启用：升级后行为不变。
        try
        {
            await ExecuteAsync(conn, "ALTER TABLE SessionPersonas ADD COLUMN Enabled INTEGER NOT NULL DEFAULT 1;", ct).ConfigureAwait(false);
            _logger.Information("已应用迁移：SessionPersonas.Enabled");
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
            // 已迁移过
        }

        // ── v20：邮件双通道（B3 / T3.1）──
        // BodyHtml：HTML 正文原文。**一律写入**（有上限），否则"按需渲染"时邮件已经不在服务器上
        //   （163 会清过期件）；旧行 NULL 表示"这封当时没存"，不等于"不是 HTML 邮件"。
        // Uid：IMAP UID。**按需读原文 / 重取 HTML 必须靠它定位**（Message-Id 检索依赖服务器
        //   支持 HEADER SEARCH，且历史上遇到过拿不到的服务器）；旧行 NULL = 只能靠 Message-Id 兜底。
        foreach (var (name, ddl) in MailColumnMigrations)
        {
            try
            {
                await ExecuteAsync(conn, ddl, ct).ConfigureAwait(false);
                _logger.Information("已应用迁移：Mails.{Column}", name);
            }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
            {
                // 已迁移过
            }
        }

        // 版本记录必须**与真实 schema 一致**：这里每次都核对，而不是"只写一次"。
        //
        // 旧写法 `INSERT ... WHERE NOT EXISTS` 只在空表时写 → 之后永远停在第一次的值，
        // 而日志里的 v6 是从常量打印的 —— 表里写着 v1、日志说 v6，等于多了一份对不上的真相。
        var recorded = await ReadSchemaVersionAsync(conn, ct).ConfigureAwait(false);

        if (recorded is null)
        {
            await using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO SchemaVersion (Version) VALUES (@version);";
            insert.Parameters.AddWithValue("@version", CurrentSchemaVersion);
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _logger.Information("schema 版本记录初始化：v{Version}", CurrentSchemaVersion);
        }
        else if (recorded.Value != CurrentSchemaVersion)
        {
            await using var update = conn.CreateCommand();
            update.CommandText = "UPDATE SchemaVersion SET Version = @version;";
            update.Parameters.AddWithValue("@version", CurrentSchemaVersion);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _logger.Warning(
                "schema 版本记录不一致：记录 v{Recorded} → 实际 v{Current}，已修正",
                recorded.Value, CurrentSchemaVersion);
        }

        _logger.Information("数据库就绪（schema v{SchemaVersion}）", CurrentSchemaVersion);
    }

    /// <summary>读取表里记录的 schema 版本；没有记录时返回 <c>null</c>。</summary>
    private static async Task<long?> ReadSchemaVersionAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Version FROM SchemaVersion LIMIT 1;";
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);

        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    private static async Task ExecuteAsync(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static readonly string[] Pragmas =
    [
        "PRAGMA journal_mode=WAL;",
        "PRAGMA busy_timeout=5000;",
        "PRAGMA foreign_keys=ON;",
    ];

    /// <summary>
    /// 消息表。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>SentAtMs</c> 存 **UTC Unix 毫秒**，不存本地时间字符串 ——
    /// 时区混用是那类「看起来正常、偶尔错 8 小时」的故障（FR-15.6）。
    /// </para>
    /// <para>
    /// 唯一索引只约束**非空**的 MessageId：平台补发或历史导入时可能没有 ID，
    /// 那种消息不能因为「ID 相同（都是 null）」被拒。
    /// </para>
    /// </remarks>
    private const string MessagesTable = """
        CREATE TABLE IF NOT EXISTS Messages (
            Id               INTEGER PRIMARY KEY AUTOINCREMENT,
            Platform         TEXT    NOT NULL,
            SessionId        TEXT    NOT NULL,
            ChatType         INTEGER NOT NULL,
            ChatId           TEXT    NOT NULL,
            MessageId        TEXT,
            SenderUserId     TEXT    NOT NULL,
            SenderGroupCard  TEXT,
            SenderNickname   TEXT,
            SenderIsFriend   INTEGER NOT NULL,
            PlainText        TEXT    NOT NULL,
            SegmentsJson     TEXT    NOT NULL,
            SentAtMs         INTEGER NOT NULL,
            ReceivedAtMs     INTEGER NOT NULL,
            ReplyToMessageId TEXT,
            Blocked          INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS IX_Messages_Session_SentAt
            ON Messages (SessionId, SentAtMs);

        CREATE UNIQUE INDEX IF NOT EXISTS UX_Messages_Platform_MessageId
            ON Messages (Platform, MessageId)
            WHERE MessageId IS NOT NULL;
        """;

    /// <summary>
    /// 会话表：只存**可覆盖的会话级配置**与活跃时间。
    /// 对话内容不在这里（在 Messages），避免同一份数据两处存。
    /// </summary>
    private const string SessionsTable = """
        CREATE TABLE IF NOT EXISTS Sessions (
            SessionId      TEXT    NOT NULL PRIMARY KEY,
            Platform       TEXT    NOT NULL,
            ChatType       INTEGER NOT NULL,
            ChatId         TEXT    NOT NULL,
            PersonaId      TEXT,
            ReplyMode      TEXT,
            CreatedAtMs    INTEGER NOT NULL,
            LastActiveAtMs INTEGER NOT NULL
        );
        """;

    /// <summary>
    /// 消息向量表（M1-C 检索用）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Vector 存 BLOB</b>（float32 小端，512 维 = 2048 字节）。
    /// 用 <c>ModelVersion</c> 标记来源模型 —— 换模型后旧向量和新查询的向量**不在同一空间**，
    /// 混用会算出无意义的分数，所以必须能识别出来整批重建。
    /// </para>
    /// <para>
    /// <b>不做 ANN 索引</b>：单会话消息量在几千条量级，全表扫描 + 点积约 10ms，
    /// 引入 HNSW 之类的索引只会增加复杂度。
    /// </para>
    /// </remarks>
    private const string EmbeddingsTable = """
        CREATE TABLE IF NOT EXISTS MessageEmbeddings (
            MessageId    INTEGER NOT NULL PRIMARY KEY,
            SessionId    TEXT    NOT NULL,
            Vector       BLOB    NOT NULL,
            Dimension    INTEGER NOT NULL,
            ModelVersion TEXT    NOT NULL,
            CreatedAtMs  INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_MessageEmbeddings_Session
            ON MessageEmbeddings (SessionId);
        """;

    /// <summary>
    /// 会话摘要（M1-C 的「温层」）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 热窗只能覆盖最近几十条，再往前就丢了。全丢掉会让 AI「忘了你之前说过什么」，
    /// 全部保留又会把上下文撑爆。摘要就是中间那层：**把旧对话压成一段话**。
    /// </para>
    /// <para>
    /// <c>CoversUpToId</c> 记录「已经压到哪条消息」，避免重复压缩，也避免漏压。
    /// </para>
    /// </remarks>
    private const string SummariesTable = """
        CREATE TABLE IF NOT EXISTS SessionSummaries (
            SessionId    TEXT    NOT NULL PRIMARY KEY,
            Summary      TEXT    NOT NULL,
            CoversUpToId INTEGER NOT NULL,
            UpdatedAtMs  INTEGER NOT NULL
        );
        """;

    /// <summary>
    /// 会话级人设覆盖（M1-D）。
    /// </summary>
    /// <remarks>
    /// 只存**被覆盖**的会话；没有记录的会话回落到全局人设。
    /// 这样切人设是「写一行」，而不是「给每个会话都复制一份」。
    /// </remarks>
    private const string PersonasTable = """
        CREATE TABLE IF NOT EXISTS SessionPersonas (
            SessionId   TEXT NOT NULL PRIMARY KEY,
            Name        TEXT NOT NULL,
            Content     TEXT NOT NULL,
            Enabled     INTEGER NOT NULL DEFAULT 1,
            UpdatedAtMs INTEGER NOT NULL
        );
        """;

/// <summary>
    /// 调用指标（耗时与 token 用量）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 每类调用记一行：LLM 调用、工具执行、向量化、检索。
    /// 客户端要做「平均耗时排序 / token 消耗」时直接查这张表。
    /// </para>
    /// <para>
    /// **只记元数据，不记内容** —— 耗时和 token 数不敏感，消息正文才敏感。
    /// </para>
    /// </remarks>
    private const string CallMetricsTable = """
        CREATE TABLE IF NOT EXISTS CallMetrics (
            Id               INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            SessionId        TEXT,
            Kind             TEXT    NOT NULL,
            ElapsedMs        REAL    NOT NULL,
            InputTokens      INTEGER,
            OutputTokens     INTEGER,
            CachedInputTokens INTEGER,
            CreatedAtMs      INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_CallMetrics_Kind_Time
            ON CallMetrics (Kind, CreatedAtMs);

        CREATE INDEX IF NOT EXISTS IX_CallMetrics_Session_Time
            ON CallMetrics (SessionId, CreatedAtMs);
        """;

    private const string SchemaVersionTable = """
        CREATE TABLE IF NOT EXISTS SchemaVersion (
            Version INTEGER NOT NULL
        );
        """;

    /// <summary>
    /// 定时任务表（M1-F）：**数据库即队列**（FR-14 / D21）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 不另建内存队列 —— 那会引入「DB 与内存两份真相」。
    /// 单实例部署下，带 <c>(Status, NextRunAtMs)</c> 索引的到期查询 &lt; 1ms。
    /// </para>
    /// <para>
    /// <c>NextRunAtMs</c> 存 **UTC Unix 毫秒**；显示与解析一律北京时间（FR-15.3）。
    /// </para>
    /// </remarks>
    /// <summary>定时任务执行审计（G 批）：谁决定发/不发/失败。</summary>
    private const string ScheduleExecutionTable = """
        CREATE TABLE IF NOT EXISTS ScheduleExecutions (
            Id          INTEGER PRIMARY KEY AUTOINCREMENT,
            TaskId      INTEGER NOT NULL,
            Outcome     TEXT    NOT NULL,
            Detail      TEXT,
            CreatedAtMs INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_ScheduleExecutions_Task
            ON ScheduleExecutions (TaskId, Id);
        """;

    /// <summary>轮次审计（K-5）：静默收轮的产物。</summary>
    private const string TurnLogTable = """
        CREATE TABLE IF NOT EXISTS TurnLogs (
            Id            INTEGER PRIMARY KEY AUTOINCREMENT,
            SessionId     TEXT    NOT NULL,
            StartedAtMs   INTEGER NOT NULL,
            EndedAtMs     INTEGER NOT NULL,
            EndReason     TEXT    NOT NULL,
            SteerCount    INTEGER NOT NULL DEFAULT 0,
            FollowUpCount INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS IX_TurnLogs_Session
            ON TurnLogs (SessionId, Id);
        """;

    /// <summary>余额采样（E 批）：供应商不提供历史，只能自己留曲线。</summary>
    private const string BillingTables = """
        CREATE TABLE IF NOT EXISTS BalanceSamples (
            Id          INTEGER PRIMARY KEY AUTOINCREMENT,
            Provider    TEXT    NOT NULL,
            Currency    TEXT    NOT NULL,
            Total       REAL    NOT NULL,
            Granted     REAL    NOT NULL,
            ToppedUp    REAL    NOT NULL,
            IsAvailable INTEGER NOT NULL,
            SampledAtMs INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_BalanceSamples_Provider_At
            ON BalanceSamples (Provider, SampledAtMs);
        """;

    /// <summary>告警投递记录 + 主人跨平台账号镜像（D 批）。</summary>
    private const string AlertTables = """
        CREATE TABLE IF NOT EXISTS Alerts (
            Id          INTEGER PRIMARY KEY AUTOINCREMENT,
            Kind        TEXT    NOT NULL,
            Platform    TEXT,
            Target      TEXT,
            Ok          INTEGER NOT NULL,
            Error       TEXT,
            CreatedAtMs INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_Alerts_Kind_Platform
            ON Alerts (Kind, Platform, CreatedAtMs);

        CREATE TABLE IF NOT EXISTS OwnerIdentities (
            Id          INTEGER PRIMARY KEY,
            DisplayName TEXT,
            CreatedAtMs INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS OwnerAccounts (
            IdentityId INTEGER NOT NULL,
            Platform   TEXT    NOT NULL,
            UserId     TEXT    NOT NULL,
            PRIMARY KEY (IdentityId, Platform, UserId)
        );
        """;

    private const string ScheduleTasksTable = """
        CREATE TABLE IF NOT EXISTS ScheduleTasks (
            Id              INTEGER PRIMARY KEY AUTOINCREMENT,
            SessionId       TEXT    NOT NULL,
            Platform        TEXT    NOT NULL,
            ChatType        INTEGER NOT NULL,
            ChatId          TEXT    NOT NULL,
            Content         TEXT    NOT NULL,
            MentionUserId   TEXT,
            RepeatKind      INTEGER NOT NULL,
            IntervalMinutes INTEGER NOT NULL,
            NextRunAtMs     INTEGER NOT NULL,
            CreatedAtMs     INTEGER NOT NULL,
            CreatedBy       TEXT    NOT NULL,
            Status          INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_ScheduleTasks_Due
            ON ScheduleTasks (Status, NextRunAtMs);

        CREATE INDEX IF NOT EXISTS IX_ScheduleTasks_Session
            ON ScheduleTasks (SessionId);
        """;

    /// <summary>
    /// 运行配置（M2-B / FR-8）：具名端点 + 角色映射 + 审计。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>配置与引导分离</b>：监听地址 / token / 密钥环路径仍在环境变量（<c>ServerOptions</c>）；
    /// 这里只存"客户端能改的部分"。
    /// </para>
    /// <para>
    /// <c>KeyCipher</c> 是 **Data Protection 加密后**的密文 —— 明文永不入库（FR-8.6）。
    /// </para>
    /// <para>
    /// <c>AuditLog</c> 只记"谁在何时对什么做了什么"，<b>不记内容</b>（FR-8.9）。
    /// </para>
    /// </remarks>
    private const string ConfigTables = """
        CREATE TABLE IF NOT EXISTS ModelEndpoints (
            Name        TEXT    PRIMARY KEY,
            BaseUrl     TEXT    NOT NULL,
            Model       TEXT    NOT NULL,
            ApiKind     INTEGER NOT NULL,
            KeyCipher   TEXT,
            UpdatedAtMs INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS RoleBindings (
            Role         TEXT PRIMARY KEY,
            EndpointName TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS AuditLog (
            Id     INTEGER PRIMARY KEY AUTOINCREMENT,
            Action TEXT    NOT NULL,
            Actor  TEXT    NOT NULL,
            Target TEXT,
            AtMs   INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_AuditLog_At ON AuditLog (AtMs);
        """;

    /// <summary>
    /// AI 侧新增的两张表（问题记录 06 · B2，v19）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ApiKeys</c>：密钥收敛后的槽位表。<c>Slot = 0</c> 是**生效**的那把，其余留档；
    /// <c>KeyCipher</c> 与端点表同口径，是 Data Protection 密文 —— **明文永不入库**。
    /// </para>
    /// <para>
    /// <c>ToolCalls</c>：全家桶（OCR / TTS / ASR）的**计费单位**计量，与 <c>CallMetrics</c> 并列。
    /// 为什么不塞进 <c>CallMetrics</c>：那张表的口径是 token / 耗时，混进「页 / 字符 / 秒」
    /// 会让现有的 `token 用量` 统计整体失真。
    /// </para>
    /// </remarks>
    private const string AiTables = """
        CREATE TABLE IF NOT EXISTS ApiKeys (
            Slot        INTEGER PRIMARY KEY,
            KeyCipher   TEXT    NOT NULL,
            UpdatedAtMs INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS ToolCalls (
            Id        INTEGER PRIMARY KEY AUTOINCREMENT,
            Kind      TEXT    NOT NULL,
            Unit      TEXT    NOT NULL,
            Amount    REAL    NOT NULL,
            SessionId TEXT,
            AtMs      INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_ToolCalls_Kind_At ON ToolCalls (Kind, AtMs);
        """;

    /// <summary>
    /// 抖音写动作（问题记录 06 · B5，v21）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 一张表干两件事：**配额计数**（<c>Action</c> + 时间窗）与**留痕**（对哪一条、成没成、一句备注）。
    /// 分开记必然出现"配额扣了但审计没记"或反过来。
    /// </para>
    /// <para>
    /// 不存正文：写出去的话属于对外内容，不属于运维审计。
    /// 两个索引对应两类查询 —— 按时间窗计数（<c>Action, AtMs</c>）与同人一次（<c>Action, TargetKey, AtMs</c>）。
    /// </para>
    /// </remarks>
    private const string DouyinWriteTable = """
        CREATE TABLE IF NOT EXISTS DouyinWrites (
            Id        INTEGER PRIMARY KEY AUTOINCREMENT,
            Action    TEXT    NOT NULL,
            TargetKey TEXT    NOT NULL,
            ItemId    TEXT,
            CommentId TEXT,
            Ok        INTEGER NOT NULL,
            Note      TEXT,
            AtMs      INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_DouyinWrites_Action_At ON DouyinWrites (Action, AtMs);
        CREATE INDEX IF NOT EXISTS IX_DouyinWrites_Action_Target ON DouyinWrites (Action, TargetKey, AtMs);
        """;

    /// <summary>
    /// 表达档位的应用前快照（schema v22 / B6）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 只存配置（档位 / 群上限 / 会话覆盖 / 规则段），**不存对话内容** ——
    /// 这是「配置回滚点」，不是聊天备份。
    /// </para>
    /// <para>
    /// <c>Checksum</c> = SHA-256(PayloadJson)：回滚前比对，不一致说明库里那份被手改过，
    /// 此时把来路不明的配置写回去比拒绝更糟。
    /// </para>
    /// <para>
    /// 为什么要这张表：档位与规则段是**手可改的提示词级配置**，改坏的直接表现是
    /// 「她说话不对劲」，而那时最想要的就是「退回刚才那版」。
    /// </para>
    /// </remarks>
    private const string ExpressSnapshotTable = """
        CREATE TABLE IF NOT EXISTS ExpressSnapshots (
            Id          INTEGER PRIMARY KEY AUTOINCREMENT,
            AtMs        INTEGER NOT NULL,
            Actor       TEXT    NOT NULL,
            PayloadJson TEXT    NOT NULL,
            Checksum    TEXT    NOT NULL
        );
        """;

    /// <summary>
    /// 历史会话迁移的**运行记录 + 逐行备份**（schema v23 / B6.5）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 迁移是「一次性改写 <c>SessionId</c>」，改了就没有第二份真相 ——
    /// 所以可逆性只能靠这两张表：<c>SessionMigrationRuns</c> 记"迁过什么、影响了多少行"，
    /// <c>SessionMigrationBackups</c> 记"哪一行是从哪儿来的"。
    /// </para>
    /// <para>
    /// <b>为什么不整库备份</b>：那是运维的事（设计 B6.5 安全约束明写）。这里只留回滚**必需**的那点信息。
    /// </para>
    /// <para>
    /// <c>RowKey</c> 是该表主键的文本形式（<c>Messages.Id</c> / <c>Sessions.SessionId</c> 等）：
    /// 回滚要靠它精确知道"哪几行是这次搬过来的"，否则会把目标会话**自己在迁移之后新产生**的行
    /// 一起搬回旧会话（那是不可逆的数据错位）。
    /// </para>
    /// <para>
    /// <c>PayloadJson</c> 只在"迁移会丢行"的三张表上写（<c>Sessions</c> 合并、<c>SessionSummaries</c> /
    /// <c>SessionPersonas</c> 主键冲突时旧行被丢弃）：这些行光有主键回不来，
    /// 必须留整行内容。其余表只改名不丢行，<c>RowKey</c> 就够。
    /// </para>
    /// </remarks>
    private const string SessionMigrationTables = """
        CREATE TABLE IF NOT EXISTS SessionMigrationRuns (
            MigrationId   TEXT    NOT NULL PRIMARY KEY,
            FromSessionId TEXT    NOT NULL,
            ToSessionId   TEXT    NOT NULL,
            AtMs          INTEGER NOT NULL,
            CountsJson    TEXT    NOT NULL,
            RevertedAtMs  INTEGER
        );

        CREATE INDEX IF NOT EXISTS IX_SessionMigrationRuns_At
            ON SessionMigrationRuns (AtMs);

        CREATE TABLE IF NOT EXISTS SessionMigrationBackups (
            MigrationId   TEXT    NOT NULL,
            TableName     TEXT    NOT NULL,
            RowKey        TEXT    NOT NULL,
            FromSessionId TEXT    NOT NULL,
            AtMs          INTEGER NOT NULL,
            PayloadJson   TEXT
        );

        CREATE INDEX IF NOT EXISTS IX_SessionMigrationBackups_Run
            ON SessionMigrationBackups (MigrationId, TableName);
        """;

    /// <summary>
    /// 运行期设置（M2-E）：回复模式这类"改完要立即生效"的小配置。
    /// </summary>
    /// <remarks>
    /// 键约定：<c>replymode.default</c>（全局）、<c>replymode:{sessionId}</c>（每聊天覆盖）。
    /// </remarks>
    private const string RuntimeSettingsTable = """
        CREATE TABLE IF NOT EXISTS RuntimeSettings (
            Key   TEXT PRIMARY KEY,
            Value TEXT NOT NULL
        );
        """;

    /// <summary>
    /// 通知落库（M2-E / FR-18）：**与消息分表**，避免污染检索。
    /// </summary>
    /// <remarks>
    /// 操作者（Actor）与被操作者（Target）**分开两列**（FR-18.4）：
    /// 「A 戳 B」只记一件事的话，AI 没法判断该对谁说话。
    /// </remarks>
    private const string NoticesTable = """
        CREATE TABLE IF NOT EXISTS Notices (
            Id               INTEGER PRIMARY KEY AUTOINCREMENT,
            SessionId        TEXT    NOT NULL,
            Platform         TEXT    NOT NULL,
            ChatType         INTEGER NOT NULL,
            ChatId           TEXT    NOT NULL,
            NoticeType       INTEGER NOT NULL,
            RawType          TEXT    NOT NULL,
            ActorUserId      TEXT,
            ActorName        TEXT,
            TargetUserId     TEXT,
            TargetName       TEXT,
            RelatedMessageId TEXT,
            OccurredAtMs     INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_Notices_Session
            ON Notices (SessionId, OccurredAtMs);
        """;

    /// <summary>
    /// 邮件接入（schema v13）：账号 / 邮件 / 摘要+转发状态。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>不进 <c>Messages</c> 表</b>：邮件是通知流，不是对话流
    /// （邮件接入设计 §1.2 / §4.4）。混进去会污染检索、摘要与向量化。
    /// </para>
    /// <para>
    /// <c>MailAccounts.SecretCipher</c> 是**加密后的授权码**，明文永不落库。
    /// <c>LastUid</c> 是增量同步水位（实施微调 M5：设计 §4.1 表结构漏了该列）。
    /// </para>
    /// <para>
    /// <c>MailSummaries.ForwardedAtMs</c> 是「汇总已转发」的状态位（实施微调 M6）：
    /// 没有它，interval / daily 模式每次都会把同一批邮件再转一遍。
    /// </para>
    /// </remarks>
    private const string MailTables = """
        CREATE TABLE IF NOT EXISTS MailAccounts (
            Id           TEXT    NOT NULL PRIMARY KEY,
            Address      TEXT    NOT NULL,
            DisplayName  TEXT,
            ImapHost     TEXT    NOT NULL,
            ImapPort     INTEGER NOT NULL,
            UseSsl       INTEGER NOT NULL,
            Username     TEXT    NOT NULL,
            SecretCipher TEXT    NOT NULL,
            Enabled      INTEGER NOT NULL,
            LastUid      INTEGER NOT NULL DEFAULT 0,
            LastSyncAtMs INTEGER,
            LastError    TEXT,
            CreatedAtMs  INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS Mails (
            Id             INTEGER PRIMARY KEY AUTOINCREMENT,
            AccountId      TEXT    NOT NULL,
            MessageId      TEXT,
            Subject        TEXT    NOT NULL,
            FromAddress    TEXT    NOT NULL,
            FromName       TEXT,
            BodyText       TEXT    NOT NULL,
            BodyHtml       TEXT,
            Uid            INTEGER,
            HasAttachments INTEGER NOT NULL,
            SentAtMs       INTEGER NOT NULL,
            ReceivedAtMs   INTEGER NOT NULL
        );

        CREATE UNIQUE INDEX IF NOT EXISTS UX_Mails_Account_MessageId
            ON Mails (AccountId, MessageId)
            WHERE MessageId IS NOT NULL;

        CREATE INDEX IF NOT EXISTS IX_Mails_ReceivedAt
            ON Mails (ReceivedAtMs);

        CREATE TABLE IF NOT EXISTS MailSummaries (
            MailId        INTEGER NOT NULL PRIMARY KEY,
            Summary       TEXT    NOT NULL,
            NeedsAction   INTEGER NOT NULL,
            Status        TEXT    NOT NULL,
            Error         TEXT,
            UpdatedAtMs   INTEGER NOT NULL,
            ForwardedAtMs INTEGER
        );

        CREATE INDEX IF NOT EXISTS IX_MailSummaries_Forwarded
            ON MailSummaries (ForwardedAtMs);
        """;

    /// <summary>
    /// v20 给 <c>Mails</c> 补的列（幂等：重复执行报 duplicate column 就跳过）。
    /// </summary>
    /// <remarks>
    /// 为什么单列一个表而不是两段 try/catch：加列这件事以后还会再发生，
    /// 一处列清单能让「这版到底加了哪些列」一眼看全，也免得复制粘贴时漏掉某个 catch。
    /// </remarks>
    private static readonly (string Column, string Ddl)[] MailColumnMigrations =
    [
        ("BodyHtml", "ALTER TABLE Mails ADD COLUMN BodyHtml TEXT;"),
        ("Uid", "ALTER TABLE Mails ADD COLUMN Uid INTEGER;"),
    ];
}
