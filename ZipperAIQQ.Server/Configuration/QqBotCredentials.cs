using Microsoft.AspNetCore.DataProtection;
using Serilog;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Configuration;

/// <summary>
/// QQ 官方平台凭据的**库内落点**与**启动回读**（2026-12-13 用户要求）。
/// </summary>
/// <remarks>
/// <para>
/// 用户原话：「QQ 是核心平台，不能算作第三方，你在现有合适的 tab 页里加上配置 AppID/Secret 的 UI」。
/// 于是凭据多了一条来源：客户端（<c>setQqBotConfig</c>）→ <c>RuntimeSettings</c> → 启动时回读。
/// </para>
/// <para>
/// <b>两条键的口径不一样，这不是笔误</b>：
/// </para>
/// <list type="bullet">
///   <item><see cref="AppIdKey"/>（<c>qqbot.appId</c>）—— **明文**。AppID 是机器人的公开身份
///   （开放平台页面 / 文档里都是它），不是密钥；明文存才能让客户端下次打开还能看出"配的是哪套机器人"。</item>
///   <item><see cref="AppSecretCipherKey"/>（<c>qqbot.appSecretCipher</c>）—— **只存密文**。
///   与 LLM key / 抖音 token 同一套做法（<see cref="ISecretProtector"/> / Data Protection），
///   密钥环（<c>server.dataProtectionKeys</c>）一丢就解不开 —— 那是"设计如此"，不是故障。</item>
/// </list>
/// <para>
/// <b>优先级：库（客户端配的） &gt; 环境变量 &gt; YAML</b>。
/// 为什么让库压过环境变量 / 文件：前两者的值是"部署时写的"，而库里的值是用户**当场在界面上改的** ——
/// 界面改完却要等运维去改 yaml 才生效，等于这个入口没用。这与
/// <see cref="Config.RuntimeSettingsOverrides"/>（运行参数：库覆盖引导配置）是同一个口径。
/// </para>
/// <para>
/// ⚠️ 回读必须在 <c>AddZipperServices</c> **之前**完成：<c>QqBotChannel</c> 拿的是
/// <see cref="ServerOptions"/> 里那份快照，晚一步覆盖就等于"配了但没生效"。
/// </para>
/// </remarks>
public static class QqBotCredentials
{
    /// <summary>机器人 AppID（**明文**落库）。</summary>
    public const string AppIdKey = "qqbot.appId";

    /// <summary>机器人 AppSecret 的密文（Data Protection；明文永不落库、永不回显）。</summary>
    public const string AppSecretCipherKey = "qqbot.appSecretCipher";

    /// <summary>凭据来源：客户端（库）。</summary>
    public const string SourceDatabase = "db";

    /// <summary>凭据来源：环境变量 / YAML（引导配置）。</summary>
    public const string SourceEnvironment = "env";

    /// <summary>凭据来源：都没有。</summary>
    public const string SourceNone = "none";

    /// <summary>
    /// 判断 secret 的来源（**只看"有没有"，不解密**）：状态接口与配置卡只需要这一位，
    /// 为了回一句"已配置"去解一次密文既没必要，也把明文往内存里多搬一趟。
    /// </summary>
    /// <param name="storedCipher">库里的密文（<c>null</c> = 从没存过）。</param>
    /// <param name="bootstrapSecret">引导配置（环境变量 / YAML）里的 secret。</param>
    public static string SecretSource(string? storedCipher, string? bootstrapSecret)
    {
        if (!string.IsNullOrEmpty(storedCipher))
        {
            return SourceDatabase;
        }

        return string.IsNullOrWhiteSpace(bootstrapSecret) ? SourceNone : SourceEnvironment;
    }

    /// <summary>
    /// 启动回读：开自己的库连接读一遍，把库里的 AppID / AppSecret 覆盖到
    /// <see cref="ServerOptions.QqBot"/> 上。读失败一律退回引导配置（配置读不出来不该让服务起不来）。
    /// </summary>
    /// <param name="options">已合并 YAML + 环境变量的引导配置。</param>
    /// <param name="connectionString">库连接串（**表已建好**：调用点在 <c>DatabaseInitializer</c> 之后）。</param>
    /// <param name="logger">日志（**只打"有 / 无 / 来源"，绝不打值**）。</param>
    public static async Task<ServerOptions> ApplyStoredAsync(
        ServerOptions options,
        string connectionString,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            await using var db = new SqliteDatabase(connectionString, logger);
            var settings = new SqliteRuntimeSettingsStore(db);

            // 解密要用**同一份密钥环 + 同一个应用名**。这里 DI 容器还没建（回读必须早于
            // AddZipperServices），所以手工建一个只做解密用的 provider；
            // 键环目录与应用名必须与 Program.cs 里 AddDataProtection(...) 那段**完全一致**，
            // 否则解出来的永远是 null（表现为"库里有密文但一直说没配置"）。
            return await ApplyAsync(options, settings, CreateProtector(options.DataProtectionKeysPath, logger), logger)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning(ex, "读取库里的 QQ 官方平台凭据失败，沿用环境变量 / YAML 里的值");
            return options;
        }
    }

    /// <summary>
    /// 覆盖逻辑本体（拆出来是为了可测：假 settings + 假 protector 就能验完整条优先级）。
    /// </summary>
    /// <remarks>
    /// 三态口径与 <see cref="Channels.DouyinOptionsService"/> 一致：
    /// <c>null</c> = 从没配过（用引导配置兜底）、<c>""</c> = 显式清空（**不再**用引导配置复活）、
    /// 非空 = 密文（解不开才回退并告警）。
    /// </remarks>
    public static async Task<ServerOptions> ApplyAsync(
        ServerOptions options,
        IRuntimeSettingsStore settings,
        ISecretProtector protector,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(logger);

        var storedAppId = TrimmedOrNull(await settings.GetAsync(AppIdKey).ConfigureAwait(false));
        var cipher = await settings.GetAsync(AppSecretCipherKey).ConfigureAwait(false);

        if (storedAppId is null && string.IsNullOrEmpty(cipher))
        {
            // 库里什么都没有：完全沿用环境变量 / YAML（老部署零迁移）
            logger.Information(
                "QQ 官方平台凭据来源：appId={AppIdSource} secret={SecretSource}（库里没存过，可在客户端「状态」页配置）",
                string.IsNullOrWhiteSpace(options.QqBot.AppId) ? SourceNone : SourceEnvironment,
                SecretSource(null, options.QqBot.AppSecret));

            return options;
        }

        var appIdSource = storedAppId is null ? SourceEnvironment : SourceDatabase;
        var secretSource = SecretSource(cipher, options.QqBot.AppSecret);

        string? secret = options.QqBot.AppSecret;
        if (!string.IsNullOrEmpty(cipher))
        {
            var plain = protector.Unprotect(cipher);
            if (plain is null)
            {
                logger.Warning(
                    "库里的 QQ AppSecret 解不开（主密钥可能已变更），回退到环境变量 / YAML");
                secretSource = string.IsNullOrWhiteSpace(options.QqBot.AppSecret)
                    ? SourceNone
                    : SourceEnvironment;
            }
            else
            {
                secret = plain;
                secretSource = SourceDatabase;
            }
        }

        var merged = options with
        {
            QqBot = options.QqBot with
            {
                AppId = storedAppId ?? options.QqBot.AppId,
                AppSecret = secret ?? string.Empty,
            },
        };

        // 只打"哪个来源 + 配没配"，**不打值**（AppID 也不打：状态接口那边是打码口径，日志不该更松）
        logger.Information(
            "QQ 官方平台凭据来源：appId={AppIdSource} secret={SecretSource}（库 > 环境变量 > YAML）",
            appIdSource, secretSource);

        return merged;
    }

    /// <summary>
    /// 建一个"只用来解库里的密文"的保护器：键环目录 + 应用名与启动后的
    /// <c>AddDataProtection()</c> 那段保持一致。
    /// </summary>
    private static ISecretProtector CreateProtector(string keysPath, ILogger logger)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(keysPath));
        Directory.CreateDirectory(directory.FullName);

        var provider = DataProtectionProvider.Create(
            directory,
            builder => builder.SetApplicationName("ZipperAIQQ"));

        logger.Debug("已用密钥环 {Path} 建好回读用的解密器", directory.FullName);
        return new DataProtectionSecretProtector(provider);
    }

    private static string? TrimmedOrNull(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
}
