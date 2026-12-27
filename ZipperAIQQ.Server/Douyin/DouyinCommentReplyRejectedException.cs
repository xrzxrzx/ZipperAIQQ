namespace ZipperAIQQ.Server.Douyin;

/// <summary>sidecar 明确返回未提交（目标未找到、编辑器未绑定等）；与传输超时 / 丢帧区分。</summary>
public sealed class DouyinCommentReplyRejectedException(string message) : Exception(message);
