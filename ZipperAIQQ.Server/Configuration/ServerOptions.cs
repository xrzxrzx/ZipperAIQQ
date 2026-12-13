using ZipperAIQQ.Agent.Llm;

namespace ZipperAIQQ.Server.Configuration;

/// <summary>
/// Server 的全部运行配置。**YAML 优先、环境变量兜底**，代码里不写死任何 URL / 模型名（FR-8.13）。
/// </summary>
/// <remarks>
/// <para>
/// 强类型化是为了让「缺哪项配置」在**启动时一次性说清**，
/// 而不是散在几十个 <c>Environment.GetEnvironmentVariable</c> 里，
/// 等到某个组件构造时才炸。
/// </para>
/// <para>
/// 环境变量 → 字段的映射集中在这一个文件；<see cref="ServerConfigLoader"/> 负责用
/// <c>config/server.yaml</c> 覆盖它，再调用 <see cref="ValidateRequired"/> 统一校验。
/// </para>
/// </remarks>
public sealed record ServerOptions
{
    // ── 通道 ──

    /// <summary>
    /// NapCat（OneBot 11）正向 WS 地址 —— **legacy，已无消费者**（B6 下线 NapCat）。
    /// </summary>
    /// <remarks>
    /// 字段保留的唯一理由：旧 <c>server.yaml</c> 里还有 <c>napcat.wsUrl</c>，删了字段会让整份配置
    /// 解析报错。<c>ServerConfigLoader</c> 照旧读入，只是**再没有人消费它**，也不再是必需项。
    /// 想复活 NapCat 见 <c>docs/99-归档/NapCat-OneBot通道归档.md</c> §四。
    /// </remarks>
    public required string NapCatWebSocketUrl { get; init; }

    /// <summary>NapCat 的 access token —— **legacy，已无消费者**（同 <see cref="NapCatWebSocketUrl"/>）。</summary>
    public string? NapCatAccessToken { get; init; }

    public IReadOnlyList<string> Whitelist { get; init; } = [];

    /// <summary>
    /// 语音转写开关（默认开）。**NapCat 下线后没有生产实现**：官方平台不提供语音转文字，
    /// 这条链（<c>fetch_ptt_text</c> 优先 + 外部 ASR 回退）随归档一并停用。
    /// 开关与超时字段保留，供归档代码取回时直接复用。
    /// </summary>
    public bool SttEnabled { get; init; } = true;

    /// <summary>
    /// 单条语音转写的墙上时间上限（毫秒，默认 8 秒）。**与 <c>ApiTimeoutSeconds</c> 分开**。
    /// </summary>
    /// <remarks>
    /// B00001：NapCat 那条链路一步卡住就是 10 秒 ×3，复用 30 秒的全局超时会让
    /// 「一条语音把事件接收卡 30~60 秒」。成功路径是秒级的，失败路径不该让消息队列陪等。
    /// 需要更宽松就在这里调大（代价是消息延迟变大）。
    /// </remarks>
    public int SttTimeoutMs { get; init; } = 8_000;

    // ── 模型 ──
    public required string LlmApiKey { get; init; }
    public required string LlmBaseUrl { get; init; }
    public required string LlmModel { get; init; }
    public LlmApiKind LlmApiKind { get; init; } = LlmApiKind.Responses;

    // ── 存储与资源 ──
    public string DatabasePath { get; init; } = "./data/zipperaiqq.db";
    public string FacesPath { get; init; } = "./config/faces.qq.json";
    public string EmbeddingModelDirectory { get; init; } = "./temp/bge-small-zh-v1.5";

    /// <summary>全局人设文件（Markdown）。会话级人设可以在运行时覆盖它。</summary>
    public string PersonaPath { get; init; } = "./config/persona.md";

    // ── 权限与工作区（M1-E，FR-6 / FR-7）──

    /// <summary>
    /// 管理员 QQ 列表：**全量文件权限**（全部会话目录）。
    /// </summary>
    /// <remarks>
    /// 默认空 = 没有管理员 = 所有文件工具不可用（deny-by-default）。
    /// </remarks>
    public IReadOnlyList<string> Admins { get; init; } = [];

    /// <summary>
    /// 工具白名单：可读写**自己当前会话**的工作区。
    /// </summary>
    /// <remarks>
    /// ⚠️ 与 <see cref="Whitelist"/>（消息过滤：「它愿意理谁」）**不是一回事** ——
    /// 这里是「谁能让它动手」。默认空。
    /// </remarks>
    public IReadOnlyList<string> ToolWhitelist { get; init; } = [];

    /// <summary>工作区根目录（FR-7.1）：其下按平台 → g/p + 会话 ID 分目录。</summary>
    public string WorkspacePath { get; init; } = "./workspace";

    /// <summary>单次读写大小上限（字节，FR-7.7）：超限拒绝，不静默截断。</summary>
    public int FileMaxBytes { get; init; } = 256 * 1024;

    // ── HTTP / WS 端点（M2-A）──

    /// <summary>监听地址（<c>host:port</c>）。默认只绑 loopback。</summary>
    public string HttpAddress { get; init; } = "127.0.0.1:5180";

    /// <summary>
    /// 鉴权 token：**非 loopback 监听时必须配**，否则拒绝启动（架构 §3.5）。
    /// </summary>
    public string? HttpToken { get; init; }

    /// <summary>
    /// Data Protection 密钥环目录（**主密钥**，FR-8.8）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 它一丢，库里所有 LLM key 都解不开 —— **必须备份**。
    /// 只走引导层（环境变量 / 本地目录），绝不入库。
    /// </remarks>
    public string DataProtectionKeysPath { get; init; } = "./data/keys";

    /// <summary>
    /// 机器人自身账号（mention 模式判断"@ 的是不是自己"）。
    /// </summary>
    /// <remarks>
    /// 留空时：mention 模式只回私聊（群聊里没法判断 @ 指向谁，宁可保守）。
    /// 多平台下这是 `qq` 的单值写法（旧配置），平台化写法见 <see cref="SelfIds"/>。
    /// </remarks>
    public string? SelfId { get; init; }

    /// <summary>
    /// 按平台的自身账号（键 = 平台，如 <c>qq</c> / <c>douyin</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 为什么不能只有一个值（决策三 / S3-A）：QQ 号与抖音 uid 完全无关，
    /// 用 QQ 的 selfId 去判断"抖音这条消息有没有 @ 我"，结果只会是永远判错。
    /// </para>
    /// <para>
    /// 配置形态：YAML 的 <c>selfIds:</c> 节。<c>qq</c> 缺省时回落到旧单值 <see cref="SelfId"/>，
    /// 老配置不需要改（迁移策略：只在读的时候回落，不往文件里写）。
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, string> SelfIds { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>取某平台的自身账号；未配置该平台时 `qq` 回落单值，其余返回 <c>null</c>。</summary>
    public string? SelfIdFor(string platform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);

        if (SelfIds.TryGetValue(platform, out var configured) && !string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return string.Equals(platform, "qq", StringComparison.OrdinalIgnoreCase) ? SelfId : null;
    }

    /// <summary>网页搜索开关（默认开；关掉时模型看不到 web_search/fetch_url）。</summary>
    public bool SearchEnabled { get; init; } = true;

    /// <summary>搜索服务基地址（默认 https://api.deepseek.com，可用环境变量覆盖）。</summary>
    public string? SearchBaseUrl { get; init; }

    // ── 外部 WS（问题记录 03 #5）──
    /// <summary>外部应用是否允许发消息（默认关）。</summary>
    public bool ExternalAllowSend { get; init; }

    /// <summary>允许外部发送的会话白名单（空 = 全部；支持 <c>qq:p*</c> 这类前缀）。</summary>
    public IReadOnlyList<string> ExternalAllowedSessions { get; init; } = [];

    /// <summary>正向 WS 目标地址（空 = 不连出）。</summary>
    public string? ExternalForwardUrl { get; init; }

    /// <summary>正向 WS 鉴权 token。</summary>
    public string? ExternalForwardToken { get; init; }

    /// <summary>反向 WS 额外监听块（host:port；启动时生效）。</summary>
    public IReadOnlyList<External.ExternalReverseServer> ExternalReverseServers { get; init; } = [];

    // ── 抖音接入（多平台通道接入 · 决策二）──

    /// <summary>
    /// 抖音 sidecar 参数（<c>douyin</c> 配置节）。
    /// </summary>
    /// <remarks>
    /// sidecar 主动连入 <c>/ws/channel</c>；默认 <see cref="Channels.DouyinOptions.Enabled"/> = false，
    /// 关着的时候端点直接 404，服务照常跑（只是多平台里少一个平台）。
    /// </remarks>
    public Channels.DouyinOptions Douyin { get; init; } = new();

    // ── 邮件接入（多平台通道接入 · 决策一 / 九）──

    /// <summary>
    /// 邮件运行参数（<c>mail</c> 配置节）。
    /// </summary>
    /// <remarks>
    /// 账号与凭据**不在这里**：它们存在 <c>MailAccounts</c> 表里（客户端可改），
    /// 这里只放策略参数。默认 <see cref="Mail.MailOptions.Enabled"/> = false（不启用就不连 IMAP）。
    /// </remarks>
    public Mail.MailOptions Mail { get; init; } = new();

    /// <summary>余额采样参数（<c>billing</c> 配置节）。</summary>
    public Billing.BillingOptions Billing { get; init; } = new();

    /// <summary>
    /// 全家桶媒体接口（<c>ai</c> 配置节）：OCR / TTS / ASR。
    /// </summary>
    /// <remarks>
    /// 三个接口**共用同一把 key**（问题记录 06 §5），所以这里只有地址与旋钮，没有 key。
    /// 关掉某个开关 = 对应工具连 schema 都不给模型。
    /// </remarks>
    public Ai.AiOptions Ai { get; init; } = new();

    /// <summary>额度闸门参数（<c>quota</c> 配置节；默认关）。</summary>
    public Billing.QuotaOptions Quota { get; init; } = new();

    /// <summary>告警策略（<c>alerts</c> 配置节）：抑制窗口。</summary>
    public Alerts.AlertOptions Alerts { get; init; } = new();

    /// <summary>通道可靠性参数（<c>channel</c> 配置节）：巡检 / 退避 / 熔断阈值。</summary>
    public ChannelReliabilityOptions ChannelReliability { get; init; } = new();

    /// <summary>
    /// 抖音 sidecar 看护参数（<c>channel</c> 节下的 <c>sidecar*</c> 键）：告警阈值 / 重启开关。
    /// </summary>
    /// <remarks>
    /// BUG-11（2026-12-13）：判据从"一根 WS"扩成四态，阈值与「要不要真的去重启进程」都要能配。
    /// 自动重启**默认关**，动线上进程必须有人显式打开。
    /// </remarks>
    public SidecarHealthOptions SidecarHealth { get; init; } = new();

    // ── QQ 平台驱动（B1：官方通道底座）──

    /// <summary>
    /// 谁接管 QQ 收发：<c>official</c>（默认，也是**唯一可用值**）| <c>napcat</c>（已归档，配了就启动失败）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// B6（2026-12-12）下线 NapCat 之后，官方通道是唯一实现。这个键**保留**是为了让
    /// 还写着 <c>napcat</c> 的旧部署得到一句明确的错误，而不是被静默换一条链路
    /// （见 <see cref="ValidateRequired"/>）。
    /// </para>
    /// <para>
    /// 取值不合法（拼错 / 空）一律按 <c>official</c> 处理，**不拒绝启动** ——
    /// 一个拼写错误不该让整个服务起不来（与 <c>douyin.driver</c> 的口径一致）。
    /// </para>
    /// </remarks>
    public string QqDriver { get; init; } = ZipperAIQQ.Channel.QqBot.QqDriver.Official;

    /// <summary>
    /// QQ 官方机器人参数（<c>qqbot</c> 节）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 凭据只从环境变量 / 进程配置读（B1）；AppSecret 加密落库是后续批次的事，
    /// 因此这里**不提供任何把 secret 写回文件的入口**。
    /// </remarks>
    public ZipperAIQQ.Channel.QqBot.QqBotOptions QqBot { get; init; } = new();

    /// <summary>是否走 QQ 官方通道（规范化后的判断，别再各自写字符串比较）。</summary>
    public bool UseOfficialQq => ZipperAIQQ.Channel.QqBot.QqDriver.IsOfficial(QqDriver);

    /// <summary>
    /// 官方平台「群消息接收」巡检间隔（分钟，默认 <b>10</b>；<c>0</c> 或负数 = 回到默认）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 迁移方案 Q-9 的运维口径：服务端定期核对 <c>bot_state.recv_msg_setting</c> 是否为 <c>all</c>，
    /// 因为群主把它改成"仅 @我"之后平台**一条群消息都不会再推**，通道本身却一切正常 ——
    /// 这种"静默失聪"只能靠主动核。间隔与 <c>OwnerScopeResolver</c> 的成功间隔同量级（10 分钟）。
    /// </para>
    /// <para>
    /// 放在顶层而不是 <c>qqbot</c> 节：<c>QqBotOptions</c> 是**通道自己的**参数（凭据 / 地址），
    /// 而"多久巡检一次"是服务端的运维节奏，属于组合根该管的事。
    /// </para>
    /// <para>
    /// 不设"关闭"开关：它是"群主悄悄把接收改成仅 @我"的唯一兜底 ——
    /// 关掉之后这种故障只能等到主人自己发现「这个群怎么一直不理人」。
    /// </para>
    /// </remarks>
    public int QqBotRecvSettingCheckMinutes { get; init; } = 10;

    // ── 发送限速（B5：G5 拍板值，旧键语义不变、只改默认值）──

    /// <summary>
    /// 全局最短发送间隔（毫秒）。默认 <b>1200</b>（B5 之前是 300）。
    /// </summary>
    /// <remarks>
    /// ⚠️ **语义不变，只是默认值下调**：显式设过 <c>ZIPPER_SEND_INTERVAL_MS</c> /
    /// <c>limits.sendIntervalMs</c> / 运行期 <c>send.intervalMs</c> 的部署**保持自己的值**
    /// （A-21：不许升级静默变慢）；没设过的走新默认。
    /// </remarks>
    public int SendIntervalMs { get; init; } = ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultGlobalIntervalMs;

    /// <summary>连续快发到多少条后进入冷却。默认 <b>4</b>（B5 之前是 10）。</summary>
    public int MaxConsecutive { get; init; } = ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultMaxConsecutive;

    /// <summary>冷却时长（毫秒）。默认 <b>15000</b>（B5 之前是 10000）。</summary>
    public int CooldownMs { get; init; } = ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultCooldownMs;

    /// <summary>
    /// 单个目标每分钟最多几条（per-target 令牌桶）。默认 <b>14</b>（官方 20 qpm 的 70%）。
    /// </summary>
    /// <remarks>B5 新增；<c>0</c> = 关掉这一层（只留全局间隔）。</remarks>
    public int SendPerTargetPerMinute { get; init; } =
        ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultPerTargetPerMinute;

    /// <summary>
    /// 单个目标每天最多几条（北京时间 0 点重置）。默认 <b>800</b>（官方 1000 条的 80%）。
    /// </summary>
    /// <remarks>B5 新增；<c>0</c> = 不限每日额度。</remarks>
    public int SendPerTargetPerDay { get; init; } =
        ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultPerTargetPerDay;

    /// <summary>
    /// 突发容量：一轮里允许连发几条不排队。默认 <b>3</b>。
    /// </summary>
    /// <remarks>
    /// B5 新增。与 Normal 预算（3 条）对齐：正常一轮正好发得完，不再"等 4 秒才出第二条"。
    /// </remarks>
    public int SendBurst { get; init; } = ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultBurst;

    /// <summary>
    /// 条数预算的**启动初值**（运行期可被 <c>reply.length*</c> 覆盖，改完立即生效）。
    /// </summary>
    /// <remarks>
    /// B5 之前这里是写死的 <c>new ReplyLengthOptions()</c>，一个配置键都没有 ——
    /// 所以「条数」这一档要改就得改代码。默认值即 G5 拍板值（1 / 3 / 5 条）。
    /// </remarks>
    public ZipperAIQQ.Agent.Length.ReplyLengthConfig ReplyLength { get; init; } = new();

    /// <summary>上下文热窗保留多少条历史（可被运行参数覆盖）。</summary>
    public int HotWindowMessages { get; init; } = 20;

    // ── 可观测 ──
    public bool OtelConsole { get; init; }

    /// <summary>
    /// 从环境变量构建。**缺项不在这里抛** —— 由 <see cref="ServerConfigLoader"/> 合并 YAML 后
    /// 调 <see cref="ValidateRequired"/> 统一校验（否则只写 YAML 的部署会在读文件前就失败）。
    /// </summary>
    public static ServerOptions FromEnvironment()
    {
        string? Optional(string name) => Environment.GetEnvironmentVariable(name);

        int IntOrDefault(string name, int fallback) =>
            int.TryParse(Optional(name), out var parsed) ? parsed : fallback;

        bool BoolOrDefault(string name, bool fallback) =>
            bool.TryParse(Optional(name), out var parsed) ? parsed : fallback;

        static IReadOnlyList<string> SplitList(string? raw) =>
            (raw ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var apiKindText = Optional("ZIPPER_LLM_APIKIND");

        // 环境变量里没写的 ai.* 键沿用类型默认值（写三种缺省常量在三处会漂）
        var aiDefaults = new Ai.AiOptions();

        return new ServerOptions
        {
            NapCatWebSocketUrl = Optional("ZIPPER_NAPCAT_WS") ?? string.Empty,
            NapCatAccessToken = Optional("ZIPPER_NAPCAT_TOKEN"),
            SearchEnabled = BoolOrDefault("ZIPPER_SEARCH_ENABLED", true),
            SearchBaseUrl = Optional("ZIPPER_SEARCH_BASEURL"),
            ExternalAllowSend = BoolOrDefault("ZIPPER_EXTERNAL_ALLOWSEND", false),
            ExternalAllowedSessions = (Optional("ZIPPER_EXTERNAL_ALLOWEDSESSIONS") ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ExternalForwardUrl = Optional("ZIPPER_EXTERNAL_FORWARDURL"),
            ExternalForwardToken = Optional("ZIPPER_EXTERNAL_FORWARDTOKEN"),
            Whitelist = (Optional("ZIPPER_WHITELIST") ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            SttEnabled = Optional("ZIPPER_STT_ENABLED") is not "0",
            SttTimeoutMs = IntOrDefault("ZIPPER_STT_TIMEOUT_MS", 8_000),

            LlmApiKey = Optional("ZIPPER_LLM_APIKEY") ?? string.Empty,
            LlmBaseUrl = Optional("ZIPPER_LLM_BASEURL") ?? string.Empty,
            LlmModel = Optional("ZIPPER_LLM_MODEL") ?? string.Empty,
            LlmApiKind = string.IsNullOrWhiteSpace(apiKindText)
                ? LlmApiKind.Responses
                : Enum.Parse<LlmApiKind>(apiKindText, ignoreCase: true),

            DatabasePath = Optional("ZIPPER_DB") ?? "./data/zipperaiqq.db",
            FacesPath = Optional("ZIPPER_FACES") ?? "./config/faces.qq.json",
            EmbeddingModelDirectory = Optional("ZIPPER_EMBEDDING_MODEL") ?? "./temp/bge-small-zh-v1.5",
            PersonaPath = Optional("ZIPPER_PERSONA") ?? "./config/persona.md",

            Admins = SplitList(Optional("ZIPPER_ADMINS")),
            ToolWhitelist = SplitList(Optional("ZIPPER_TOOL_WHITELIST")),
            WorkspacePath = Optional("ZIPPER_WORKSPACE") ?? "./workspace",
            FileMaxBytes = IntOrDefault("ZIPPER_FILE_MAX_BYTES", 256 * 1024),

            HttpAddress = Optional("ZIPPER_HTTP_ADDR") ?? "127.0.0.1:5180",
            HttpToken = Optional("ZIPPER_HTTP_TOKEN"),
            DataProtectionKeysPath = Optional("ZIPPER_DP_KEYS") ?? "./data/keys",
            SelfId = Optional("ZIPPER_SELF_ID"),

            // B5：旧三键**语义不变、只改默认值**（1200 / 4 / 15000）；
            // 显式设过的部署保持自己的值，没设过的走新默认。
            SendIntervalMs = IntOrDefault(
                "ZIPPER_SEND_INTERVAL_MS", ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultGlobalIntervalMs),
            MaxConsecutive = IntOrDefault(
                "ZIPPER_MAX_CONSECUTIVE", ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultMaxConsecutive),
            CooldownMs = IntOrDefault(
                "ZIPPER_COOLDOWN_MS", ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultCooldownMs),

            // B5 新增：per-target 桶 / 每日额度 / 突发容量
            SendPerTargetPerMinute = IntOrDefault(
                "ZIPPER_SEND_PER_TARGET_PER_MINUTE",
                ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultPerTargetPerMinute),
            SendPerTargetPerDay = IntOrDefault(
                "ZIPPER_SEND_PER_TARGET_PER_DAY",
                ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultPerTargetPerDay),
            SendBurst = IntOrDefault(
                "ZIPPER_SEND_BURST", ZipperAIQQ.Channel.Throttling.SendRateOptions.DefaultBurst),

            // B5：条数预算（字 / 条）；运行期键 reply.length* 会覆盖这里的值
            ReplyLength = new ZipperAIQQ.Agent.Length.ReplyLengthConfig
            {
                Short = new ZipperAIQQ.Agent.Length.ReplyLengthBudget(
                    IntOrDefault("ZIPPER_REPLY_SHORT_CHARS",
                        ZipperAIQQ.Agent.Length.ReplyLengthConfig.DefaultShortChars),
                    IntOrDefault("ZIPPER_REPLY_SHORT_MESSAGES",
                        ZipperAIQQ.Agent.Length.ReplyLengthConfig.DefaultShortMessages)),
                Normal = new ZipperAIQQ.Agent.Length.ReplyLengthBudget(
                    IntOrDefault("ZIPPER_REPLY_NORMAL_CHARS",
                        ZipperAIQQ.Agent.Length.ReplyLengthConfig.DefaultNormalChars),
                    IntOrDefault("ZIPPER_REPLY_NORMAL_MESSAGES",
                        ZipperAIQQ.Agent.Length.ReplyLengthConfig.DefaultNormalMessages)),
                Long = new ZipperAIQQ.Agent.Length.ReplyLengthBudget(
                    IntOrDefault("ZIPPER_REPLY_LONG_CHARS",
                        ZipperAIQQ.Agent.Length.ReplyLengthConfig.DefaultLongChars),
                    IntOrDefault("ZIPPER_REPLY_LONG_MESSAGES",
                        ZipperAIQQ.Agent.Length.ReplyLengthConfig.DefaultLongMessages)),
            },

            Ai = new Ai.AiOptions
            {
                BaseUrl = Optional("ZIPPER_AI_BASEURL") ?? aiDefaults.BaseUrl,
                OcrEnabled = BoolOrDefault("ZIPPER_AI_OCR_ENABLED", aiDefaults.OcrEnabled),
                TtsEnabled = BoolOrDefault("ZIPPER_AI_TTS_ENABLED", aiDefaults.TtsEnabled),
                AsrEnabled = BoolOrDefault("ZIPPER_AI_ASR_ENABLED", aiDefaults.AsrEnabled),
                TtsVoiceId = Optional("ZIPPER_AI_TTS_VOICE") ?? aiDefaults.TtsVoiceId,
                TtsFormat = Optional("ZIPPER_AI_TTS_FORMAT") ?? aiDefaults.TtsFormat,
                TtsOutputDir = Optional("ZIPPER_AI_TTS_OUTPUTDIR") ?? aiDefaults.TtsOutputDir,
                TimeoutSeconds = IntOrDefault("ZIPPER_AI_TIMEOUT", aiDefaults.TimeoutSeconds),
                MaxUploadBytes = IntOrDefault("ZIPPER_AI_MAXUPLOAD", aiDefaults.MaxUploadBytes),
            },

            OtelConsole = Optional("ZIPPER_OTEL_CONSOLE") == "1",

            // Q-9：官方平台群接收设置的巡检间隔（分钟；0 或负数回到默认 10 分钟）
            QqBotRecvSettingCheckMinutes = IntOrDefault("ZIPPER_QQBOT_RECV_CHECK_MINUTES", 10),

            // ── QQ 平台驱动 + 官方机器人（B1）──
            // 凭据只走环境变量：B1 不落盘、不回显、不进 YAML（加密落库是后续批次）
            QqDriver = ZipperAIQQ.Channel.QqBot.QqDriver.Normalize(Optional("ZIPPER_QQ_DRIVER")),
            QqBot = new ZipperAIQQ.Channel.QqBot.QqBotOptions
            {
                AppId = Optional("ZIPPER_QQBOT_APPID") ?? string.Empty,
                AppSecret = Optional("ZIPPER_QQBOT_SECRET") ?? string.Empty,
                ApiBase = Optional("ZIPPER_QQBOT_API_BASE") ?? "https://api.bot.qq.com",
                WebSocketUrl = Optional("ZIPPER_QQBOT_WS_URL") ?? string.Empty,
            },
        };
    }

    /// <summary>
    /// 校验必需项（**YAML 合并之后**调用）。缺一项就拒绝启动，不带半个配置继续跑。
    /// </summary>
    /// <param name="skipQqBotCredentials">
    /// <c>true</c> = **先不判**官方通道的 AppID / AppSecret。
    /// </param>
    /// <remarks>
    /// 为什么要留一个"先不判"的开关（2026-12-13）：QQ 凭据现在多了一条来源 ——
    /// 客户端配、加密落库（见 <see cref="QqBotCredentials"/>）。而这条来源**必须先建库才能读**，
    /// 启动流程是「配置加载 → 建库 → 回读凭据」，配置加载那一刻还没法判断"库里有值没有"。
    /// 所以加载器用 <c>skipQqBotCredentials: true</c> 先放行，等回读把值灌进
    /// <see cref="QqBot"/> 之后再调一次**完整**校验（<c>Program.cs</c>）——
    /// 里外都没有时照样拒绝启动，只是那句话晚了几十毫秒。
    /// </remarks>
    /// <exception cref="InvalidOperationException">缺少必需配置，或选了已归档的 <c>napcat</c> 驱动。</exception>
    public void ValidateRequired(bool skipQqBotCredentials = false)
    {
        // ── 0. 已归档的驱动：fail-fast，不静默回落 ──
        // B6（2026-12-12）NapCat / OneBot 通道已下线。配成 qq.driver=napcat 的部署必须
        // **明确失败**：静默改走官方通道会让它"以为跑在旧链路上"，而实际账号 / 会话 / 名单全变了一遍。
        // 这里刻意抛**单独**一条消息（不走下面的 missing 汇总）：它要告诉人的是三件事 ——
        // ① 已归档 ② 归档点在哪 ③ 想回切看哪份文档。
        if (ZipperAIQQ.Channel.QqBot.QqDriver.IsRetired(QqDriver))
        {
            throw new InvalidOperationException(
                "qq.driver=napcat 已不可用：NapCat / OneBot 11 通道已于 2026-12-12 归档下线（B6）。" +
                "归档点：tag archive/napcat-onebot-2026-12 / 分支 archive/napcat（指向 9df5e9d）。" +
                "想回切旧通道，取回步骤与要恢复的四处接线见 docs/99-归档/NapCat-OneBot通道归档.md。" +
                "继续跑官方通道请把 qq.driver 改成 official（或直接删掉这个键，默认就是 official）。");
        }

        var missing = new List<string>();

        // 走官方通道时必须配好 AppID / AppSecret。
        // （NapCat 的 wsUrl 曾是必需项 —— B6 之后它没有意义了，这个判断已删：
        //   留着它会让「官方通道也起不来」，而这正是下线 NapCat 的目的反面。）
        if (UseOfficialQq && !QqBot.IsConfigured && !skipQqBotCredentials)
        {
            missing.Add(
                "ZIPPER_QQBOT_APPID / ZIPPER_QQBOT_SECRET（qq.driver=official 时必需；" +
                "也可以在客户端「状态」页的「QQ 官方平台」卡片里配，加密落库、重启生效）");
        }

        if (string.IsNullOrWhiteSpace(LlmApiKey))
        {
            missing.Add("ZIPPER_LLM_APIKEY（或 llm.apiKey）");
        }

        if (string.IsNullOrWhiteSpace(LlmBaseUrl))
        {
            missing.Add("ZIPPER_LLM_BASEURL（或 llm.baseUrl）");
        }

        if (string.IsNullOrWhiteSpace(LlmModel))
        {
            missing.Add("ZIPPER_LLM_MODEL（或 llm.model）");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"缺少必需配置：{string.Join("、", missing)}。" +
                "可写在 config/server.yaml 或环境变量；参考 scripts/run-server.template.ps1 了解完整清单。");
        }
    }
}
