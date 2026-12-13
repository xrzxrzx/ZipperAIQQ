namespace ZipperAIQQ.Server.Configuration;

/// <summary>
/// 抖音 sidecar 看护参数（YAML <c>server.yaml</c> 的 <c>channel</c> 节，键名 <c>sidecar*</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么这些参数要能配：BUG-11（2026-12-13 真机，约每 3 天掉一次线）暴露出
/// 「判据只看一根 WS」的漏洞 —— WS 活着、页面早崩了，服务端却一直显示"已连接"。
/// 判据扩成四态之后，阈值（静默多久算死）和重启动作（要不要真的去拉进程）都必须能在线上调，
/// 而不是改代码重发。
/// </para>
/// <para>
/// <b>自动重启默认关闭</b>：它会去动线上进程。默认关 = 先把"看得见"（告警）补上，
/// 「动手」必须有人显式打开。
/// </para>
/// </remarks>
public sealed record SidecarHealthOptions
{
    /// <summary>WS 断开多久之后告警（秒）。默认 3 分钟（sidecar 自己重连通常几秒内完成）。</summary>
    public int AlertAfterSeconds { get; init; } = 180;

    /// <summary>
    /// WS 还在、但多久没收到**入站帧**就判定"页面 / 订阅死了"（秒）。默认 5 分钟。
    /// </summary>
    /// <remarks>
    /// 取值要 &gt; 2 倍 <c>browser.state</c> 的推送周期（sidecar 每 60 秒一帧），
    /// 否则一次卡顿就会误报；5 分钟 = 连丢 5 帧，基本只剩真死。
    /// </remarks>
    public int SilentAlertSeconds { get; init; } = 300;

    /// <summary>是否允许自动重启 sidecar 进程。**默认 <c>false</c>**（会影响线上进程，先让人显式打开）。</summary>
    public bool RestartEnabled { get; init; }

    /// <summary>
    /// 重启命令（如 <c>schtasks /end /tn X &amp; schtasks /run /tn X</c>）。
    /// </summary>
    /// <remarks>
    /// 配置优先；没配时回落到环境变量 <c>ZIPPER_SIDECAR_RESTART_CMD</c>（老部署方式不受影响）。
    /// 两个都没有 = 只告警、不猜平台怎么重启（服务端要保持跨平台）。
    /// </remarks>
    public string? RestartCommand { get; init; }

    /// <summary>两次自动重启的最小间隔（秒）。默认 600（沿用既有的 10 分钟冷却）。</summary>
    public int RestartCooldownSeconds { get; init; } = 600;
}
