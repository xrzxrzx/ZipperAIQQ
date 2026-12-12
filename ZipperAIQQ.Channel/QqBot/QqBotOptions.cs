namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// QQ 平台驱动（<c>qq.driver</c>）：决定**谁接管** QQ 的收发。
/// </summary>
/// <remarks>
/// <para>
/// 官方通道（v2 API + 官方网关）与 NapCat（OneBot 11）是**两个平台**（<c>qqbot</c> / <c>qq</c>），
/// 但用户侧只有"QQ"一个概念 —— 所以需要一个开关说清「这一版跑哪套」。
/// </para>
/// <para>
/// <b>默认 <see cref="NapCat"/></b>：B1 只交付底座，不让官方通道接管真实流量
/// （迁移方案 G-8 / A-6：回切路径必须存在）。
/// </para>
/// </remarks>
public static class QqDriver
{
    /// <summary>OneBot 11 / NapCat（默认）。</summary>
    public const string NapCat = "napcat";

    /// <summary>QQ 官方机器人（群 + 单聊，intents = 1&lt;&lt;25）。</summary>
    public const string Official = "official";

    /// <summary>是否认得这个驱动值（大小写不敏感）。</summary>
    public static bool IsKnown(string? driver) =>
        string.Equals(driver, NapCat, StringComparison.OrdinalIgnoreCase)
        || string.Equals(driver, Official, StringComparison.OrdinalIgnoreCase);

    /// <summary>规范化成小写；认不出（含空）一律回落 <see cref="NapCat"/>。</summary>
    public static string Normalize(string? driver) =>
        IsKnown(driver) ? driver!.Trim().ToLowerInvariant() : NapCat;

    /// <summary>是否走官方通道。</summary>
    public static bool IsOfficial(string? driver) =>
        string.Equals(driver, Official, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// QQ 官方机器人通道的配置（<c>qqbot.*</c>）。
/// </summary>
/// <remarks>
/// <para>
/// ⚠️ <see cref="AppSecret"/> **不能明文落盘**：B1 阶段只从环境变量 / 进程配置读
/// （<c>ZIPPER_QQBOT_SECRET</c>）。加密落库（对齐 <c>ISecretProtector</c> 的既有做法）
/// 是后续批次的事 —— 那时这里会变成"从库里解出来的值"，而不是直接读环境变量。
/// </para>
/// <para>
/// 默认值全部取自 2026-12-11/12 的实机实测（见 <c>docs/待办/B0-前置实测-执行手册.md</c>），
/// 不按官方文档抄：网关地址、心跳间隔、token 寿命都与文档不一致。
/// </para>
/// </remarks>
public sealed record QqBotOptions
{
    /// <summary>
    /// 可订阅的事件位（唯一实测可用值）。
    /// </summary>
    /// <remarks>
    /// <b>只能是 <c>1&lt;&lt;25</c>（33554432）</b>：全订阅会被网关回 <c>op=9</c> 并
    /// <c>close 4014 disallowed intents</c>（实测）。
    /// </remarks>
    public const int DefaultIntents = 1 << 25;

    /// <summary>机器人 AppID。</summary>
    public string AppId { get; init; } = string.Empty;

    /// <summary>机器人 AppSecret（**不落盘、不打印**）。</summary>
    public string AppSecret { get; init; } = string.Empty;

    /// <summary>HTTP API 根地址（2026-08-10 起统一为 <c>https://api.bot.qq.com</c>）。</summary>
    public string ApiBase { get; init; } = "https://api.bot.qq.com";

    /// <summary>
    /// 网关 WS 地址；**留空 = 自动取** <c>GET /gateway/bot</c> 返回的 <c>url</c>。
    /// </summary>
    /// <remarks>实测该接口返回 <c>wss://api.sgroup.qq.com/websocket</c>（与 API 域名不同）。</remarks>
    public string WebSocketUrl { get; init; } = string.Empty;

    /// <summary>identify 时上报的 intents（见 <see cref="DefaultIntents"/>）。</summary>
    public int Intents { get; init; } = DefaultIntents;

    /// <summary>建立 WS 连接并完成握手（Hello + Identify）的超时。</summary>
    public int ConnectTimeoutSeconds { get; init; } = 15;

    /// <summary>单次 HTTP API 调用的超时。</summary>
    public int ApiTimeoutSeconds { get; init; } = 30;

    /// <summary>
    /// 提前多少秒刷新 access_token。
    /// </summary>
    /// <remarks>
    /// ⚠️ 返回体里的 <c>expires_in</c> 是**现有 token 的剩余寿命**（实测见过 7010 s / 1350 s），
    /// 不是固定 7200 —— 所以提前量必须相对"本次拿到的寿命"算，不能假设"每次都满 7200"。
    /// </remarks>
    public int TokenRefreshLeadSeconds { get; init; } = 60;

    /// <summary>AppID / AppSecret 是否都配了（没配就不该启动官方通道）。</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(AppId) && !string.IsNullOrWhiteSpace(AppSecret);
}
