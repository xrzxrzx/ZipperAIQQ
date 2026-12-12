namespace ZipperAIQQ.Storage.Sessions;

/// <summary>
/// 一张表的迁移影响行数（契约里就是 <c>{ name, rows }</c>）。
/// </summary>
/// <param name="Name">表名，与 <see cref="SqliteSessionMigrationStore"/> 里的清单逐字一致。</param>
/// <param name="Rows">预览时 = 将被改写的行数；迁移/回滚时 = 实际改动的行数。</param>
public sealed record SessionMigrationTableRows(string Name, int Rows);

/// <summary>
/// 迁移预演结果：**只看不改**。
/// </summary>
/// <param name="FromSessionId">源会话（旧，<c>qq:p…</c>）。</param>
/// <param name="ToSessionId">目标会话（新，<c>qqbot:p…</c>）。</param>
/// <param name="Tables">10 张表逐个的影响行数。</param>
/// <param name="Warnings">给人看的中文提示（冲突 / 空操作 / 迁移后仍会怎样）。</param>
public sealed record SessionMigrationPreview(
    string FromSessionId,
    string ToSessionId,
    IReadOnlyList<SessionMigrationTableRows> Tables,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 迁移或回滚的执行结果。
/// </summary>
/// <param name="MigrationId">这次迁移的编号 —— **回滚的唯一凭据**，必须回显给用户留存。</param>
/// <param name="FromSessionId">源会话。</param>
/// <param name="ToSessionId">目标会话。</param>
/// <param name="Tables">本次实际改动的行数（回滚时是"反向还原"的行数）。</param>
/// <param name="Warnings">执行期提示（冲突处置 / 被丢弃的行）。</param>
/// <param name="AtMs">执行时刻（UTC 毫秒）。</param>
public sealed record SessionMigrationResult(
    string MigrationId,
    string FromSessionId,
    string ToSessionId,
    IReadOnlyList<SessionMigrationTableRows> Tables,
    IReadOnlyList<string> Warnings,
    long AtMs);

/// <summary>
/// 迁移被**前置条件**拒绝（参数不合规 / 目标不存在 / 已在迁移中）。
/// </summary>
/// <remarks>
/// 单独一个异常类型，是为了让 HTTP 层能把它稳定映射成 <c>400 + 可读中文原因</c>，
/// 而不用去猜"这个 <see cref="InvalidOperationException"/> 是参数问题还是实现炸了"。
/// </remarks>
public sealed class SessionMigrationException : Exception
{
    public SessionMigrationException(string message)
        : base(message)
    {
    }

    public SessionMigrationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 历史会话迁移（B6.5）：把旧会话（<c>qq:p…</c>）的全部数据改写到一个新会话（<c>qqbot:p…</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是"改写"而不是"别名表"</b>：别名方案要让所有读路径（热窗 / 摘要 / 人设 / 调度）
/// 都跟着 union，改动面比一次性改写大得多；而改写 + 备份表 + 回滚是更小、更可验证的形态
/// （设计 §4 B6.5 结论）。
/// </para>
/// <para>
/// <b>只迁私聊</b>：官方平台没有"群号 ↔ group_openid"的映射（B0 §3.5 实测），
/// 群聊目标只能靠人猜；而群历史的价值主要在"这段对话发生过"，靠跨会话检索照样查得到。
/// 所以 <c>qq:g*</c> 一律拒绝，错误文案要把这一点说清。
/// </para>
/// <para>
/// <b>串行</b>：迁移中途被打断就是半个会话迁过去 —— 这种状态谁也修不好。
/// 因此全局只允许一个迁移/回滚在跑，撞上就**明确拒绝**（不排队、不等待）。
/// </para>
/// </remarks>
public interface ISessionMigrationStore
{
    /// <summary>
    /// 预演：各表会改写多少行、有哪些冲突。**只读，不改任何数据**。
    /// </summary>
    /// <exception cref="SessionMigrationException">
    /// 前置条件不满足（<c>from</c> 不是 <c>qq:p*</c>、<c>to</c> 不是 <c>qqbot:p*</c>、
    /// 目标是群聊、<c>from == to</c>、目标会话不存在）。
    /// </exception>
    Task<SessionMigrationPreview> PreviewAsync(string from, string to, CancellationToken ct = default);

    /// <summary>
    /// 执行迁移：在**一个事务**里改写 10 张表的 <c>SessionId</c>，并留下回滚所需的备份。
    /// </summary>
    /// <param name="from">源会话（必须 <c>qq:p*</c>）。</param>
    /// <param name="to">目标会话（必须 <c>qqbot:p*</c>）。</param>
    /// <param name="createTargetSession">
    /// 目标不存在时是否创建 <c>Sessions</c> 行。**只有"主人绑定后自动迁移"这一条路允许为 true**
    /// （那时目标会话还没人说过话，而对应关系已经确定）；人工路径一律 false，防止把历史写进一个
    /// 谁也没验证过的目标。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="SessionMigrationException">前置条件不满足，或已有迁移在跑。</exception>
    Task<SessionMigrationResult> MigrateAsync(
        string from,
        string to,
        bool createTargetSession = false,
        CancellationToken ct = default);

    /// <summary>
    /// 按备份回滚一次迁移（把 <c>to</c> 上"这次搬过来的行"还原回 <c>from</c>）。
    /// </summary>
    /// <remarks>
    /// 只回滚**这次迁移搬过来的**行：目标会话在迁移之后自己产生的新消息留在原地。
    /// 无差别地把 <c>to</c> 下所有行搬回 <c>from</c> 会把两个会话的历史搅在一起 —— 那比不回滚更糟。
    /// </remarks>
    /// <param name="migrationId">迁移编号（由 <see cref="MigrateAsync"/> 返回）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="SessionMigrationException">记录不存在 / 已回滚过 / 已有迁移在跑。</exception>
    Task<SessionMigrationResult> RevertAsync(string migrationId, CancellationToken ct = default);

    /// <summary>
    /// 某会话在库里是否**出现过**（<c>Sessions</c> 有行，或任意业务表有它的行）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 不只看 <c>Sessions</c> 表：那张表在本项目里**从来没被写过**（建了表但无写入方），
    /// 只认它会让"目标会话存在"永远为假 —— 详见实现里的说明。
    /// </remarks>
    Task<bool> SessionExistsAsync(string sessionId, CancellationToken ct = default);
}
