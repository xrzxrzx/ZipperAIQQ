namespace ZipperAIQQ.Server.Alerts;

/// <summary>系统级告警类型（与业务通知 <c>NoticeType</c> 分开）。</summary>
public enum AlertKind
{
    /// <summary>通道熔断（连续失败达阈值）。</summary>
    ChannelDown = 0,

    /// <summary>通道恢复。</summary>
    ChannelRecovered = 1,

    /// <summary>模型连续失败（额度 / 服务异常）。</summary>
    LlmFailBurst = 2,

    /// <summary>额度预警（达到 70%）。</summary>
    QuotaWarn = 3,

    /// <summary>额度硬线（停非关键调用）。</summary>
    QuotaHardStop = 4,

    /// <summary>定时任务连续失败。</summary>
    ScheduleFailBurst = 5,

    /// <summary>邮件转发卡住（多轮失败）。</summary>
    MailForwardStuck = 6,

    /// <summary>主人反馈（业务通知抄送）投递失败。</summary>
    OwnerFeedbackFailed = 7,

    /// <summary>官方平台的群「消息接收」不再是全量（<c>recv_msg_setting != all</c>）。</summary>
    /// <remarks>
    /// 不复用 <see cref="ChannelDown"/>：抑制窗口是按 (Kind, Platform) 去重的，
    /// 共用同一个 Kind 会让"某个群接收设置被改"与"通道熔断"互相压掉 ——
    /// 两件事同时发生时，主人只会收到其中一条。
    /// </remarks>
    RecvSettingOff = 8,
}
