using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Agent.Security;

/// <summary>
/// 一次工具调用需要的上下文（**由平台注入，模型无法伪造**）。
/// </summary>
public sealed record ToolCallContext
{
    public required ChatRef Chat { get; init; }
    public required SenderInfo Sender { get; init; }
    public required Role Role { get; init; }

    /// <summary>
    /// 本轮合并进来的原始消息（含图片等段，按时间正序）。空表示这一轮没有入站消息（如定时任务）。
    /// </summary>
    /// <remarks>
    /// 门禁判定的输入是 <see cref="Role"/>，这个字段不参与判定 ——
    /// 它存在是因为有些工具要**处理对方刚发来的东西**（<c>gallery_save</c> 存"这条消息里的图"）。
    /// 由平台注入，模型伪造不了。
    /// </remarks>
    public IReadOnlyList<IncomingMessage> Batch { get; init; } = [];

    /// <summary>当前这条消息的段（与 <see cref="Batch"/> 最后一条同源，省得工具自己再取一次）。</summary>
    public IReadOnlyList<MessageSegment> Segments { get; init; } = [];
}

/// <summary>权限判定结果。</summary>
/// <param name="Allowed">是否放行。</param>
/// <param name="Reason">拒绝原因（会**回填给模型**，见 FR-6.4）。</param>
public sealed record PermissionDecision(bool Allowed, string? Reason)
{
    public static PermissionDecision Allow() => new(true, null);

    public static PermissionDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// 接缝 C：工具执行前的权限门禁（FR-6）。
/// </summary>
/// <remarks>
/// 拒绝时**返回说明而不是抛异常** —— 让模型知道「你调不了」，从而换个方式回答（FR-6.4）。
/// 抛异常只会让它以为工具坏了，然后反复重试。
/// </remarks>
public interface IPermissionGate
{
    /// <summary>按能力 + 上下文判定。</summary>
    PermissionDecision Check(ToolCapability capability, ToolCallContext context);

    /// <summary>该角色能不能用这个能力（用于「连工具都不给模型看」）。</summary>
    bool IsAllowed(ToolCapability capability, Role role);
}
