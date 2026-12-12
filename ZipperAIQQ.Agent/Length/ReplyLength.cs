using ZipperAIQQ.Agent.Express;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Agent.Length;

/// <summary>回复长度场景（R-11 / J-1）。</summary>
public enum ReplyLengthScene
{
    /// <summary>群里插话 / 闲聊：能短则短。</summary>
    Short = 0,

    /// <summary>正常对话：给到要点即可。</summary>
    Normal = 1,

    /// <summary>对方明确要「详细说说」：允许长。</summary>
    Long = 2,
}

/// <summary>单轮预算（R-11 / J-1：字数 + 条数双上限）。</summary>
public sealed record ReplyLengthBudget(int MaxChars, int MaxMessages);

/// <summary>
/// 条数预算的**配置形状**（不可变）：YAML / 环境变量 / 运行期快照都用它。
/// </summary>
/// <remarks>
/// <para>
/// B5 之前条数是**写死在代码里**的（<c>new ReplyLengthOptions()</c>，一个配置键都没有），
/// 所以「改条数要重新编译」—— 这条路径现在通到这里。
/// </para>
/// <para>
/// 默认值是 G5 拍板值：Short 120 字 / 1 条、Normal 600 字 / 3 条、Long 1500 字 / 5 条。
/// 条数下调有两个原因：① 一轮刷 5~8 条本身就"像机器人"；
/// ② 官方**单聊被动回复上限 4 次**，常规预算原来是 5 条，迁移后必然有一条发不出去。
/// </para>
/// </remarks>
public sealed record ReplyLengthConfig
{
    /// <summary>Short 场景默认字数。</summary>
    public const int DefaultShortChars = 120;

    /// <summary>Short 场景默认条数（插话就一句）。</summary>
    public const int DefaultShortMessages = 1;

    /// <summary>Normal 场景默认字数。</summary>
    public const int DefaultNormalChars = 600;

    /// <summary>Normal 场景默认条数。</summary>
    public const int DefaultNormalMessages = 3;

    /// <summary>Long 场景默认字数。</summary>
    public const int DefaultLongChars = 1_500;

    /// <summary>Long 场景默认条数。</summary>
    public const int DefaultLongMessages = 5;

    /// <summary>总开关（关掉 = 只留软提示，回退到 R-11 之前的行为）。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>群里插话 / 闲聊。</summary>
    public ReplyLengthBudget Short { get; init; } = new(DefaultShortChars, DefaultShortMessages);

    /// <summary>正常对话（主路径）。</summary>
    public ReplyLengthBudget Normal { get; init; } = new(DefaultNormalChars, DefaultNormalMessages);

    /// <summary>对方要求「详细说说」。</summary>
    public ReplyLengthBudget Long { get; init; } = new(DefaultLongChars, DefaultLongMessages);

    /// <summary>归一化：字数与条数都至少 1（0 条预算会让模型永远发不出话）。</summary>
    public ReplyLengthConfig Normalize() => this with
    {
        Short = Sanitize(Short),
        Normal = Sanitize(Normal),
        Long = Sanitize(Long),
    };

    private static ReplyLengthBudget Sanitize(ReplyLengthBudget budget) =>
        new(Math.Max(1, budget.MaxChars), Math.Max(1, budget.MaxMessages));
}

/// <summary>
/// **运行期生效**的条数预算：ChatAgent 持有同一个实例，读的时候拿到当前快照。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不是「每轮换一个新对象」：<c>ChatAgentDependencies</c> 在 Agent 池构建时就冻结了
/// （一个会话一个实例，池一辈子只建一次），换对象等于要动 ChatAgent 的取用路径。
/// 改成「同一个可变容器 + 内部原子替换快照」之后，
/// 运行期改条数**不用重启、也不用改调用方** —— 这就是 A-22 要的那个"立即生效"。
/// </para>
/// <para>
/// 线程安全靠 <see cref="Volatile"/> 读写一个不可变引用：读者永远看到一份**完整**的旧值或新值，
/// 不会出现「字数换了、条数还是旧的」这种半套配置。
/// </para>
/// </remarks>
public sealed class ReplyLengthOptions
{
    private ReplyLengthConfig _current;

    /// <summary>默认配置（G5 拍板值）。</summary>
    public ReplyLengthOptions()
        : this(new ReplyLengthConfig())
    {
    }

    /// <summary>按配置构造（启动时用）。</summary>
    public ReplyLengthOptions(ReplyLengthConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _current = config.Normalize();
    }

    /// <summary>当前生效的配置快照。</summary>
    public ReplyLengthConfig Current => Volatile.Read(ref _current);

    public bool Enabled => Current.Enabled;

    public ReplyLengthBudget Short => Current.Short;

    public ReplyLengthBudget Normal => Current.Normal;

    public ReplyLengthBudget Long => Current.Long;

    /// <summary>替换生效值。</summary>
    /// <returns>是否真的变了（没变就不打日志、不折腾）。</returns>
    public bool Apply(ReplyLengthConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var next = config.Normalize();
        var previous = Current;

        if (previous == next)
        {
            return false;
        }

        Volatile.Write(ref _current, next);
        return true;
    }
}

/// <summary>
/// 条数预算的**运行期配置键**与读取逻辑（`reply.length*`）。
/// </summary>
/// <remarks>
/// <para>
/// 存 <c>RuntimeSettings</c> 而不是 <c>server.yaml</c>：条数是「改完要立刻看效果」的旋钮，
/// 与回复模式 / 表达档位同类。YAML 里的 <c>reply.shortMessages</c> 只是**启动初值**，
/// 运行期以这里读到的值为准（没写过的键回落 YAML）。
/// </para>
/// <para>
/// 六个键分别对应三个场景的「字数 / 条数」—— 字数也一并暴露，
/// 因为「压成一段话」和「多分一条」是同一个旋钮的两端，只放开一半等于没法调。
/// </para>
/// </remarks>
public static class ReplyLengthSettings
{
    /// <summary>Short 场景字数键。</summary>
    public const string ShortCharsKey = "reply.lengthShortChars";

    /// <summary>Short 场景条数键。</summary>
    public const string ShortMessagesKey = "reply.lengthShortMessages";

    /// <summary>Normal 场景字数键。</summary>
    public const string NormalCharsKey = "reply.lengthNormalChars";

    /// <summary>Normal 场景条数键。</summary>
    public const string NormalMessagesKey = "reply.lengthNormalMessages";

    /// <summary>Long 场景字数键。</summary>
    public const string LongCharsKey = "reply.lengthLongChars";

    /// <summary>Long 场景条数键。</summary>
    public const string LongMessagesKey = "reply.lengthLongMessages";

    /// <summary>全部键（观测 / 日志用）。</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        ShortCharsKey, ShortMessagesKey,
        NormalCharsKey, NormalMessagesKey,
        LongCharsKey, LongMessagesKey,
    ];

    /// <summary>
    /// 从运行期设置读出当前配置；没写过的键沿用 <paramref name="startup"/>。
    /// </summary>
    /// <remarks>读失败不抛：条数是"锦上添花"的旋钮，读不到就用启动值继续。</remarks>
    public static async Task<ReplyLengthConfig> ReadAsync(
        IRuntimeSettingsStore settings,
        ReplyLengthConfig startup,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(startup);

        async Task<int> ReadIntAsync(string key, int fallback)
        {
            var raw = await settings.GetAsync(key, ct).ConfigureAwait(false);
            return int.TryParse(
                raw,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : fallback;
        }

        var shortChars = await ReadIntAsync(ShortCharsKey, startup.Short.MaxChars).ConfigureAwait(false);
        var shortMessages = await ReadIntAsync(ShortMessagesKey, startup.Short.MaxMessages).ConfigureAwait(false);
        var normalChars = await ReadIntAsync(NormalCharsKey, startup.Normal.MaxChars).ConfigureAwait(false);
        var normalMessages = await ReadIntAsync(NormalMessagesKey, startup.Normal.MaxMessages).ConfigureAwait(false);
        var longChars = await ReadIntAsync(LongCharsKey, startup.Long.MaxChars).ConfigureAwait(false);
        var longMessages = await ReadIntAsync(LongMessagesKey, startup.Long.MaxMessages).ConfigureAwait(false);

        // Normalize：库里可能存着 0 条（或迁移遗留的脏值），
        // 归一化成"至少 1 条"，否则模型会一条也发不出来
        return (startup with
        {
            Short = new ReplyLengthBudget(shortChars, shortMessages),
            Normal = new ReplyLengthBudget(normalChars, normalMessages),
            Long = new ReplyLengthBudget(longChars, longMessages),
        }).Normalize();
    }
}

/// <summary>
/// 场景判据 + 预算（R-11 / J-1）。
/// </summary>
/// <remarks>
/// <para>
/// 判据**复用 JEV**（2026-11-06 拍板）：不新增模型调用，只看
/// <see cref="IReplyModeDecider.GetModeAsync"/> 的模式 + 是否私聊/被 @。
/// 「jev 模式下群里没被 @ 却允许插话」= 闲聊插嘴 → 短预算；私聊/被 @ → 正常预算。
/// </para>
/// <para>
/// 用户显式要详细（「详细说说」「展开讲讲」）→ 长预算，优先级最高（拍板：关键词解除）。
/// </para>
/// </remarks>
public static class ReplyLengthPolicy
{
    private static readonly string[] DetailKeywords =
        ["详细", "展开", "具体说", "细细说", "多说点", "认真说", "完整说"];

    public static bool WantsDetail(string? text) =>
        !string.IsNullOrWhiteSpace(text) &&
        DetailKeywords.Any(k => text.Contains(k, StringComparison.Ordinal));

    public static ReplyLengthScene Decide(
        ReplyMode mode, ChatType chatType, bool mentioned, string? text)
    {
        if (WantsDetail(text))
        {
            return ReplyLengthScene.Long;
        }

        // 群里 JEV 放行的「插话」场景：对方没点名，别写小作文
        if (mode == ReplyMode.Jev && chatType == ChatType.Group && !mentioned)
        {
            return ReplyLengthScene.Short;
        }

        return ReplyLengthScene.Normal;
    }

    public static ReplyLengthBudget BudgetFor(ReplyLengthScene scene, ReplyLengthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return scene switch
        {
            ReplyLengthScene.Short => options.Short,
            ReplyLengthScene.Long => options.Long,
            _ => options.Normal,
        };
    }

    /// <summary>
    /// 表达档位联动（问题记录 06 B6 / 表达档位设计 §4）：**只放大不缩小**。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么必须联动：现状的预算本身就是「把话说短」的闸门 ——
    /// 规则段再怎么放开，预算照样把话掐住，「放得开」就成了一句空话。
    /// </para>
    /// <para>
    /// ⚠️ 条数**至少 +1**：<c>2 × 1.5 = 3</c> 还好，但 <c>2 × 1.0</c> 与整数截断随时会让
    /// 「放开」在短预算场景下等于没发生（群里插话正是最常见的场景）。
    /// 条数用**向下取整**是为了对上设计文档的数值表（600 字 / 5 条 → close = 900 / 7，不是 8）。
    /// </para>
    /// <para>
    /// B5 之后基础条数变小（1/3/5），放大仍然只在「亲近 / 露骨」档才发生 ——
    /// 日常档**原样返回**，所以 G5 的下调不会被这条联动偷偷抵消。
    /// </para>
    /// </remarks>
    public static ReplyLengthBudget ApplyExpress(ReplyLengthBudget budget, ExpressLevel level)
    {
        ArgumentNullException.ThrowIfNull(budget);

        var factor = level switch
        {
            ExpressLevel.Close => 1.5,
            ExpressLevel.Explicit => 2.0,
            _ => 1.0,
        };

        // 日常档原样返回：倍数 1.0 也要走同一条路，免得以后有人以为日常档「少算了一次」
        if (factor <= 1.0)
        {
            return budget;
        }

        var chars = (int)(budget.MaxChars * factor);
        var messages = Math.Max(budget.MaxMessages + 1, (int)(budget.MaxMessages * factor));

        return new ReplyLengthBudget(chars, messages);
    }

    /// <summary>
    /// 兜底裁剪：压到最后一个完整句（。！？；\n）以内；找不到句末就硬切。
    /// </summary>
    /// <remarks>
    /// 只在「模型改写后仍然超长」或改写失败时用 —— 拍板要求优先让模型重写，
    /// 这里保证绝不会出现「说到一半断了」的观感。
    /// </remarks>
    public static string TrimToBudget(string text, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChars);

        if (text.Length <= maxChars)
        {
            return text;
        }

        var window = text[..maxChars];
        var lastStop = window.LastIndexOfAny(['。', '！', '？', '；', '\n', '.', '!', '?', ';']);

        return lastStop > maxChars / 3
            ? window[..(lastStop + 1)].TrimEnd()
            : window.TrimEnd();
    }
}
