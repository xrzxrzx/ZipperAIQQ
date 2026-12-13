using System.Globalization;
using Serilog;
using ZipperAIQQ.Agent.Llm;
using YamlDotNet.RepresentationModel;

namespace ZipperAIQQ.Server.Configuration;

/// <summary>
/// 从 <c>config/server.yaml</c> 读配置（**优先级高于环境变量**）。
/// </summary>
/// <remarks>
/// <para>
/// 由来：以前所有配置都是环境变量，改个端口要改启动脚本 —— 用户明确要求
/// 「服务端要有一个配置文件存所有配置，最好是 yaml」。
/// </para>
/// <para>
/// <b>优先级</b>：YAML &gt; 环境变量 &gt; 默认值。
/// 之所以让 YAML 压过环境变量：配置文件是"这台机器怎么跑"的正式声明，
/// 而环境变量更多是部署时的临时覆盖手段。两者都在时以文件为准，行为更好预期。
/// 环境变量仍保留为**必需项的兜底**（YAML 没写时用它）。
/// </para>
/// <para>
/// 找不到 YAML 时完全退回环境变量 —— 老部署方式不受影响。
/// </para>
/// </remarks>
public static class ServerConfigLoader
{
    /// <summary>默认配置文件路径（相对工作目录）。</summary>
    public const string DefaultPath = "config/server.yaml";

    /// <summary>
    /// 读配置（环境变量 → YAML 覆盖 → 必需项校验）。
    /// </summary>
    /// <param name="configPath">yaml 路径；<c>null</c> = <c>ZIPPER_CONFIG</c> 或 <c>config/server.yaml</c>。</param>
    /// <param name="logger">日志。</param>
    /// <param name="deferQqBotCredentials">
    /// <c>true</c> = **先不判**官方通道的 AppID / AppSecret（2026-12-13）。
    /// </param>
    /// <remarks>
    /// <paramref name="deferQqBotCredentials"/> 只给 <c>Program.cs</c> 的真实启动用：QQ 凭据现在
    /// 还能由客户端配、加密落库，而"库里有不有"要等建库之后才知道。启动流程因此变成
    /// 「加载（跳过凭据）→ 建库 → 回读凭据 → <see cref="ServerOptions.ValidateRequired()"/> 完整校验」。
    /// 其余必需项（<c>llm.*</c> 等）照旧在这里就判定 —— 它们没有第二条来源。
    /// </remarks>
    public static ServerOptions Load(
        string? configPath = null,
        ILogger? logger = null,
        bool deferQqBotCredentials = false)
    {
        var options = ServerOptions.FromEnvironment();

        var path = configPath
            ?? Environment.GetEnvironmentVariable("ZIPPER_CONFIG")
            ?? DefaultPath;

        if (!File.Exists(path))
        {
            logger?.Information("没有配置文件 {Path}，沿用环境变量", path);
            options.ValidateRequired(skipQqBotCredentials: deferQqBotCredentials);
            return options;
        }

        var (merged, loaded) = ReadFromFile(path, options, logger);
        merged.ValidateRequired(skipQqBotCredentials: deferQqBotCredentials);

        if (loaded)
        {
            logger?.Information("已加载配置文件 {Path}", path);
        }

        return merged;
    }

    /// <summary>
    /// 读 YAML 并覆盖环境变量；**读失败只告警并回退**（配置写错不该让服务起不来）。
    /// 必需项校验放在调用方 —— 回退后的配置同样要校验。
    /// </summary>
    /// <returns>合并结果，以及「文件是否真的被读入」（日志只在读入时打"已加载"）。</returns>
    private static (ServerOptions Options, bool Loaded) ReadFromFile(
        string path, ServerOptions fallback, ILogger? logger)
    {
        try
        {
            var yaml = new YamlStream();
            using (var reader = new StreamReader(path))
            {
                yaml.Load(reader);
            }

            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            {
                logger?.Warning("配置文件 {Path} 是空的或格式不对，沿用环境变量", path);
                return (fallback, false);
            }

            return (Apply(root, fallback), true);
        }
        catch (Exception ex)
        {
            // 配置写错不该让服务起不来 —— 明确告警后沿用环境变量
            logger?.Warning(ex, "读取配置文件 {Path} 失败，沿用环境变量", path);
            return (fallback, false);
        }
    }

    private static ServerOptions Apply(YamlMappingNode root, ServerOptions o)
    {
        var s = new YamlSection(root);

        return o with
        {
            // ── server ──
            HttpAddress = s.Str("server", "httpAddress", o.HttpAddress)!,
            HttpToken = s.Str("server", "httpToken", o.HttpToken),
            DatabasePath = s.Str("server", "database", o.DatabasePath)!,
            DataProtectionKeysPath = s.Str("server", "dataProtectionKeys", o.DataProtectionKeysPath)!,
            OtelConsole = s.Bool("server", "otelConsole", o.OtelConsole),

            // ── napcat ──
            NapCatWebSocketUrl = s.Str("napcat", "wsUrl", o.NapCatWebSocketUrl)!,
            NapCatAccessToken = s.Str("napcat", "token", o.NapCatAccessToken),
            SelfId = s.Str("napcat", "selfId", o.SelfId),
            // 按平台的自身账号（多平台）：selfIds: { qq: "...", douyin: "..." }
            SelfIds = s.MapSection("selfIds", o.SelfIds),
            // ── qq / qqbot（B1 收尾：官方通道的驱动开关与参数）──
            // 优先级与本加载器既有口径一致：YAML > 环境变量 > 默认值。
            // ⚠️ appSecret **刻意不从 YAML 读**：它是机密，只走 ZIPPER_QQBOT_SECRET。
            //    server.yaml 会被部署脚本备份、也可能被误提交，明文密钥一旦落盘就收不回来
            //    （AGENTS.md §七：机密明文绝不进仓库）。加密落库是后续批次的事。
            QqDriver = ZipperAIQQ.Channel.QqBot.QqDriver.Normalize(s.Str("qq", "driver", o.QqDriver)),
            QqBot = o.QqBot with
            {
                AppId = s.Str("qqbot", "appId", o.QqBot.AppId) ?? string.Empty,
                ApiBase = s.Str("qqbot", "apiBase", o.QqBot.ApiBase) ?? o.QqBot.ApiBase,
                WebSocketUrl = s.Str("qqbot", "wsUrl", o.QqBot.WebSocketUrl) ?? string.Empty,
                Intents = s.Int("qqbot", "intents", o.QqBot.Intents),
                ConnectTimeoutSeconds = s.Int("qqbot", "connectTimeoutSeconds", o.QqBot.ConnectTimeoutSeconds),
                ApiTimeoutSeconds = s.Int("qqbot", "apiTimeoutSeconds", o.QqBot.ApiTimeoutSeconds),
                TokenRefreshLeadSeconds = s.Int("qqbot", "tokenRefreshLeadSeconds", o.QqBot.TokenRefreshLeadSeconds),
            },

            SearchEnabled = s.Bool("search", "enabled", o.SearchEnabled),
            SearchBaseUrl = s.Str("search", "baseUrl", o.SearchBaseUrl),
            ExternalAllowSend = s.Bool("external", "allowSend", o.ExternalAllowSend),
            ExternalAllowedSessions = (s.Str("external", "allowedSessions", string.Join(',', o.ExternalAllowedSessions)) ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ExternalForwardUrl = s.Str("external", "forwardUrl", o.ExternalForwardUrl),
            ExternalForwardToken = s.Str("external", "forwardToken", o.ExternalForwardToken),

            // ── douyin（多平台通道接入 · 抖音 sidecar）──
            Douyin = o.Douyin with
            {
                Enabled = s.Bool("douyin", "enabled", o.Douyin.Enabled),
                Token = s.Str("douyin", "token", o.Douyin.Token),
                SendTimeoutMs = s.Int("douyin", "sendTimeoutMs", o.Douyin.SendTimeoutMs),
                MaxTextLength = s.Int("douyin", "maxTextLength", o.Douyin.MaxTextLength),
                QueryTimeoutMs = s.Int("douyin", "queryTimeoutMs", o.Douyin.QueryTimeoutMs),

                // 视频理解（B4）：键名摊平成两级，同 B2-b / B3 的偏差（加载器只认 section → key）
                Video = o.Douyin.Video with
                {
                    Enabled = s.Bool("douyin", "videoEnabled", o.Douyin.Video.Enabled),
                    MaxFrames = s.Int("douyin", "videoMaxFrames", o.Douyin.Video.MaxFrames),
                    FrameMaxWidth = s.Int("douyin", "videoFrameMaxWidth", o.Douyin.Video.FrameMaxWidth),
                    MaxVideoMb = s.Int("douyin", "videoMaxVideoMb", o.Douyin.Video.MaxVideoMb),
                    TimeoutSeconds = s.Int("douyin", "videoTimeoutSeconds", o.Douyin.Video.TimeoutSeconds),
                    MaxAudioSeconds = s.Int("douyin", "videoMaxAudioSeconds", o.Douyin.Video.MaxAudioSeconds),
                    AudioWindowSeconds = s.Int("douyin", "videoAudioWindowSeconds", o.Douyin.Video.AudioWindowSeconds),
                },

                // 评论区（B5）：同样摊平成两级
                Comment = o.Douyin.Comment with
                {
                    Enabled = s.Bool("douyin", "commentEnabled", o.Douyin.Comment.Enabled),
                    MaxPages = s.Int("douyin", "commentMaxPages", o.Douyin.Comment.MaxPages),
                    MaxComments = s.Int("douyin", "commentMaxComments", o.Douyin.Comment.MaxComments),
                    TimeoutSeconds = s.Int("douyin", "commentTimeoutSeconds", o.Douyin.Comment.TimeoutSeconds),
                    WriteEnabled = s.Bool("douyin", "commentWriteEnabled", o.Douyin.Comment.WriteEnabled),
                    CommentPerDay = s.Int("douyin", "commentPerDay", o.Douyin.Comment.CommentPerDay),
                    ReplyPerDay = s.Int("douyin", "commentReplyPerDay", o.Douyin.Comment.ReplyPerDay),
                    ReplyIntervalSeconds = s.Int("douyin", "commentReplyIntervalSeconds", o.Douyin.Comment.ReplyIntervalSeconds),
                    ReplyOncePerTarget = s.Bool("douyin", "commentReplyOncePerTarget", o.Douyin.Comment.ReplyOncePerTarget),
                    // 评论 @ 通知（BUG-07）：两个键都默认关 —— 没有绑定的话 YAML 里写死也永远只是 false
                    NoticeEnabled = s.Bool("douyin", "commentNoticeEnabled", o.Douyin.Comment.NoticeEnabled),
                    NoticeAutoReplyEnabled = s.Bool("douyin", "commentNoticeAutoReplyEnabled", o.Douyin.Comment.NoticeAutoReplyEnabled),
                },
            },

            // ── billing / quota ──
            Billing = o.Billing with
            {
                BalanceEnabled = s.Bool("billing", "balanceEnabled", o.Billing.BalanceEnabled),
                SampleMinutes = s.Int("billing", "sampleMinutes", o.Billing.SampleMinutes),
            },
            Quota = o.Quota with
            {
                Enabled = s.Bool("quota", "enabled", o.Quota.Enabled),
                Window = s.Str("quota", "window", o.Quota.Window)!,
                LimitCny = s.Decimal("quota", "limitCny", o.Quota.LimitCny),
                WarnRatio = s.Decimal("quota", "warnRatio", o.Quota.WarnRatio),
            },

            // ── alerts（告警抑制窗口）──
            Alerts = o.Alerts with
            {
                SuppressMinutes = s.Int("alerts", "suppressMinutes", o.Alerts.SuppressMinutes),
            },

            // ── channel（通道可靠性：巡检 / 退避 / 熔断）──
            ChannelReliability = o.ChannelReliability with
            {
                PollSeconds = s.Int("channel", "pollSeconds", o.ChannelReliability.PollSeconds),
                BackoffBaseSeconds = s.Int("channel", "backoffBaseSeconds", o.ChannelReliability.BackoffBaseSeconds),
                BackoffMaxSeconds = s.Int("channel", "backoffMaxSeconds", o.ChannelReliability.BackoffMaxSeconds),
                OpenAfterFailures = s.Int("channel", "openAfterFailures", o.ChannelReliability.OpenAfterFailures),
                OpenCooldownSeconds = s.Int("channel", "openCooldownSeconds", o.ChannelReliability.OpenCooldownSeconds),
            },

            // ── channel / sidecar 看护（BUG-11：四态判据 + 兜底重启）──
            // 自动重启**默认跟随"有没有重启命令"**（不写这个键 = 配了命令就开），
            // 显式 false 才关 —— 旧部署只靠环境变量 ZIPPER_SIDECAR_RESTART_CMD，行为不能变。
            // 键名摊平成 <c>channel.sidecar*</c>：加载器只认 section → key 两级（与 douyin.video* 同口径）。
            SidecarHealth = o.SidecarHealth with
            {
                AlertAfterSeconds = s.Int("channel", "sidecarAlertAfterSeconds", o.SidecarHealth.AlertAfterSeconds),
                SilentAlertSeconds = s.Int("channel", "sidecarSilentSeconds", o.SidecarHealth.SilentAlertSeconds),
                // 可空三态：键不存在 = null（跟随命令）；写了 true/false 就用写的那个。
                // 不能给 Bool() 一个 bool 兜底 —— 那会把"没配"和"配了 false"混成同一件事。
                RestartEnabled = s.TryBool("channel", "sidecarRestartEnabled"),
                RestartCommand = s.Str("channel", "sidecarRestartCommand", o.SidecarHealth.RestartCommand),
                RestartCooldownSeconds = s.Int("channel", "sidecarRestartCooldownSeconds", o.SidecarHealth.RestartCooldownSeconds),
            },

            // ── llm ──
            LlmApiKey = s.Str("llm", "apiKey", o.LlmApiKey)!,
            LlmBaseUrl = s.Str("llm", "baseUrl", o.LlmBaseUrl)!,
            LlmModel = s.Str("llm", "model", o.LlmModel)!,
            LlmApiKind = s.ApiKind("llm", "apiKind", o.LlmApiKind),

            // ── mail（多平台通道接入 · 邮件）──
            Mail = o.Mail with
            {
                Enabled = s.Bool("mail", "enabled", o.Mail.Enabled),
                InitialDays = s.Int("mail", "initialDays", o.Mail.InitialDays),
                PollIntervalSeconds = s.Int("mail", "pollIntervalSeconds", o.Mail.PollIntervalSeconds),
                MaxBodyChars = s.Int("mail", "maxBodyChars", o.Mail.MaxBodyChars),
                SummaryEnabled = s.Bool("mail", "summaryEnabled", o.Mail.SummaryEnabled),
                MaxConcurrentSummaries = s.Int("mail", "maxConcurrentSummaries", o.Mail.MaxConcurrentSummaries),
                SummaryRetryCount = s.Int("mail", "summaryRetryCount", o.Mail.SummaryRetryCount),
                PersonaDigest = s.Bool("mail", "personaDigest", o.Mail.PersonaDigest),
                DigestMode = s.EnumValue("mail", "digestMode", o.Mail.DigestMode),
                DigestIntervalMinutes = s.Int("mail", "digestIntervalMinutes", o.Mail.DigestIntervalMinutes),
                DailyAtHour = s.Int("mail", "dailyAtHour", o.Mail.DailyAtHour),
                ForwardRetryCount = s.Int("mail", "forwardRetryCount", o.Mail.ForwardRetryCount),

                // 双通道（B3）：键名摊平成两级（加载器只认 section → key，见 B2-b 偏差表）
                RenderEnabled = s.Bool("mail", "renderEnabled", o.Mail.RenderEnabled),
                RenderMaxBodyHtmlKb = s.Int("mail", "renderMaxBodyHtmlKb", o.Mail.RenderMaxBodyHtmlKb),
                RenderMaxImages = s.Int("mail", "renderMaxImages", o.Mail.RenderMaxImages),
                RenderMaxConcurrent = s.Int("mail", "renderMaxConcurrent", o.Mail.RenderMaxConcurrent),
                RenderTimeoutSeconds = s.Int("mail", "renderTimeoutSeconds", o.Mail.RenderTimeoutSeconds),
                RenderAllowRemote = s.Bool("mail", "renderAllowRemote", o.Mail.RenderAllowRemote),
                RenderScriptPath = s.Str("mail", "renderScriptPath", o.Mail.RenderScriptPath)!,
                RenderTempDir = s.Str("mail", "renderTempDir", o.Mail.RenderTempDir)!,
                RenderNodePath = s.Str("mail", "renderNodePath", o.Mail.RenderNodePath)!,
                RenderPlaywrightDir = s.Str("mail", "renderPlaywrightDir", o.Mail.RenderPlaywrightDir)!,
                RawMaxChars = s.Int("mail", "rawMaxChars", o.Mail.RawMaxChars),
            },

            // ── ai（全家桶媒体：OCR / TTS / ASR）──
            Ai = o.Ai with
            {
                BaseUrl = s.Str("ai", "baseUrl", o.Ai.BaseUrl)!,
                OcrEnabled = s.Bool("ai", "ocrEnabled", o.Ai.OcrEnabled),
                TtsEnabled = s.Bool("ai", "ttsEnabled", o.Ai.TtsEnabled),
                AsrEnabled = s.Bool("ai", "asrEnabled", o.Ai.AsrEnabled),
                TtsVoiceId = s.Str("ai", "ttsVoiceId", o.Ai.TtsVoiceId)!,
                TtsFormat = s.Str("ai", "ttsFormat", o.Ai.TtsFormat)!,
                TtsOutputDir = s.Str("ai", "ttsOutputDir", o.Ai.TtsOutputDir)!,
                TimeoutSeconds = s.Int("ai", "timeoutSeconds", o.Ai.TimeoutSeconds),
                MaxUploadBytes = s.Int("ai", "maxUploadBytes", o.Ai.MaxUploadBytes),
                SilkDecodeScript = s.Str("ai", "silkDecodeScript", o.Ai.SilkDecodeScript)!,
                NodePath = s.Str("ai", "nodePath", o.Ai.NodePath)!,
                FfmpegPath = s.Str("ai", "ffmpegPath", o.Ai.FfmpegPath)!,
                AsrTempDir = s.Str("ai", "asrTempDir", o.Ai.AsrTempDir)!,
            },

            // ── limits ──
            SendIntervalMs = s.Int("limits", "sendIntervalMs", o.SendIntervalMs),
            MaxConsecutive = s.Int("limits", "maxConsecutive", o.MaxConsecutive),
            CooldownMs = s.Int("limits", "cooldownMs", o.CooldownMs),

            // B5：per-target 令牌桶 / 每日额度 / 突发容量（与运行期 send.* 键一一对应）
            SendPerTargetPerMinute = s.Int("limits", "perTargetPerMinute", o.SendPerTargetPerMinute),
            SendPerTargetPerDay = s.Int("limits", "perTargetPerDay", o.SendPerTargetPerDay),
            SendBurst = s.Int("limits", "burst", o.SendBurst),

            // B5：条数预算（字 / 条）。运行期键 reply.length* 会覆盖这里的**启动初值**
            ReplyLength = o.ReplyLength with
            {
                Short = new ZipperAIQQ.Agent.Length.ReplyLengthBudget(
                    s.Int("reply", "shortChars", o.ReplyLength.Short.MaxChars),
                    s.Int("reply", "shortMessages", o.ReplyLength.Short.MaxMessages)),
                Normal = new ZipperAIQQ.Agent.Length.ReplyLengthBudget(
                    s.Int("reply", "normalChars", o.ReplyLength.Normal.MaxChars),
                    s.Int("reply", "normalMessages", o.ReplyLength.Normal.MaxMessages)),
                Long = new ZipperAIQQ.Agent.Length.ReplyLengthBudget(
                    s.Int("reply", "longChars", o.ReplyLength.Long.MaxChars),
                    s.Int("reply", "longMessages", o.ReplyLength.Long.MaxMessages)),
            },

            FileMaxBytes = s.Int("limits", "fileMaxBytes", o.FileMaxBytes),
            HotWindowMessages = s.Int("limits", "hotWindowMessages", o.HotWindowMessages),

            // ── access ──
            Admins = s.List("access", "admins", o.Admins),
            ToolWhitelist = s.List("access", "toolWhitelist", o.ToolWhitelist),
            Whitelist = s.List("access", "whitelist", o.Whitelist),

            // ── paths ──
            FacesPath = s.Str("paths", "faces", o.FacesPath)!,
            PersonaPath = s.Str("paths", "persona", o.PersonaPath)!,
            WorkspacePath = s.Str("paths", "workspace", o.WorkspacePath)!,
            EmbeddingModelDirectory = s.Str("paths", "embeddingModel", o.EmbeddingModelDirectory)!,
        };
    }

    /// <summary>YAML 小节读取器：缺项一律回落到传进来的默认值。</summary>
    private readonly struct YamlSection(YamlMappingNode root)
    {
        private YamlNode? Node(string section, string key)
        {
            if (root.Children.TryGetValue(new YamlScalarNode(section), out var sec) &&
                sec is YamlMappingNode map &&
                map.Children.TryGetValue(new YamlScalarNode(key), out var value))
            {
                return value;
            }

            return null;
        }

        public string? Str(string section, string key, string? fallback)
        {
            var node = Node(section, key);
            if (node is not YamlScalarNode scalar || string.IsNullOrWhiteSpace(scalar.Value))
            {
                return fallback;
            }

            var v = scalar.Value.Trim();

            // 支持空字符串表示"清空"（比如 selfId 想留空）
            return v;
        }

        /// <summary>小数（金额 / 比例）；解析失败回落默认值。</summary>
        public decimal Decimal(string section, string key, decimal fallback) =>
            Node(section, key) is YamlScalarNode s
            && decimal.TryParse(s.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v)
                ? v
                : fallback;

        public int Int(string section, string key, int fallback) =>
            Node(section, key) is YamlScalarNode s
            && int.TryParse(s.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                ? v
                : fallback;

        public bool Bool(string section, string key, bool fallback)
        {
            if (Node(section, key) is not YamlScalarNode s)
            {
                return fallback;
            }

            return s.Value?.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" => true,
                "false" or "0" or "no" => false,
                _ => fallback,
            };
        }

        /// <summary>
        /// 可空布尔：**键不存在**返回 <c>null</c>，存在则按 <c>true/false/1/0/yes/no</c> 解析。
        /// </summary>
        /// <remarks>
        /// 与 <see cref="Bool"/> 的区别只在"没配"这一种情况：Bool 会把它当成兜底值，
        /// 于是"没配"与"配了 false"无法区分 —— 而 BUG-11 的自动重启恰好要求区分
        /// （没配 = 跟随命令、配了 false = 明确关掉）。值写错时仍按 <c>null</c>（= 没配）。
        /// </remarks>
        public bool? TryBool(string section, string key) =>
            Node(section, key) is YamlScalarNode s
                ? s.Value?.Trim().ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" => true,
                    "false" or "0" or "no" => false,
                    _ => null,
                }
                : null;

        public IReadOnlyList<string> List(string section, string key, IReadOnlyList<string> fallback)
        {
            if (Node(section, key) is not YamlSequenceNode seq)
            {
                return fallback;
            }

            return seq.Children
                .OfType<YamlScalarNode>()
                .Select(n => n.Value?.Trim())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v!)
                .ToList();
        }

        public LlmApiKind ApiKind(string section, string key, LlmApiKind fallback) =>
            Node(section, key) is YamlScalarNode s
            && Enum.TryParse<LlmApiKind>(s.Value, ignoreCase: true, out var v)
                ? v
                : fallback;

        /// <summary>任意枚举（大小写不敏感）；写错就回落默认值，不让一个拼写错误把服务卡住。</summary>
        public TEnum EnumValue<TEnum>(string section, string key, TEnum fallback)
            where TEnum : struct, Enum =>
            Node(section, key) is YamlScalarNode s
            && Enum.TryParse<TEnum>(s.Value, ignoreCase: true, out var v)
                ? v
                : fallback;

        /// <summary>
        /// 读一整节「标量 → 标量」的映射（如 <c>selfIds:</c>）。空节 / 全空值 → 回落。
        /// </summary>
        /// <remarks>
        /// 与其它成员不同，这一节本身就是 map（不是 section→key→value 的两层查找）。
        /// </remarks>
        public IReadOnlyDictionary<string, string> MapSection(
            string section, IReadOnlyDictionary<string, string> fallback)
        {
            if (!root.Children.TryGetValue(new YamlScalarNode(section), out var node) ||
                node is not YamlMappingNode map)
            {
                return fallback;
            }

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (keyNode, valueNode) in map.Children)
            {
                if (keyNode is not YamlScalarNode { Value: { } rawKey } ||
                    valueNode is not YamlScalarNode { Value: { } rawValue })
                {
                    continue;
                }

                var key = rawKey.Trim();
                var value = rawValue.Trim();
                if (key.Length == 0 || value.Length == 0)
                {
                    continue;
                }

                result[key] = value;
            }

            return result.Count > 0 ? result : fallback;
        }
    }
}
