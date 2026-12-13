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

    /// <summary>
    /// 是否允许自动重启 sidecar 进程。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>null</c>（默认）= **跟随"有没有重启命令"**：配了命令（配置项或环境变量
    /// <c>ZIPPER_SIDECAR_RESTART_CMD</c>）就自动重启。
    /// </para>
    /// <para>
    /// 为什么默认不是 <c>false</c>：BUG-11 上线当天就踩到了 —— 旧版只看"有没有命令"，
    /// 而生产 <c>run.cmd</c> 里早就配了 <c>ZIPPER_SIDECAR_RESTART_CMD</c>，
    /// 自动重启**一直在工作**（真机日志 14:22:24 就有一条成功的重启）。
    /// 默认写 <c>false</c> 等于一次发布**静默把已经在用的自愈关掉** ——
    /// 既违背"既有行为不能变"，也正好是这个 bug 要治的病。
    /// </para>
    /// <para>
    /// 要关就显式写 <c>false</c>；要给未配命令的环境强制开启则写 <c>true</c>（但会因没命令而只告警）。
    /// </para>
    /// </remarks>
    public bool? RestartEnabled { get; init; }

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
