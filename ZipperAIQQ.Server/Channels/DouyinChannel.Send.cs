using Serilog;
using ZipperAIQQ.Channel.Failures;

namespace ZipperAIQQ.Server.Channels;

public sealed partial class DouyinChannel
{
    // ─────────────────────────── 发送 / 查询 ───────────────────────────

    /// <summary>发一帧并等 ack；超时/失败抛异常（不吞）。</summary>
    /// <returns>降级说明（<c>reply_to</c> 等）；没有降级返回 <c>null</c>。</returns>
    private async Task<(string? Degraded, string? Delivery)> SendAndAwaitAckAsync(
        IDouyinConnection connection,
        string requestId,
        string json,
        int sequence,
        int total,
        CancellationToken ct)
    {
        var completion = new TaskCompletionSource<DouyinAck>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = string.Empty;

        // 先登记再发：ack 可能比 SendAsync 的返回还快
        _pendingAcks[requestId] = completion;
        try
        {
            try
            {
                await connection.SendAsync(json, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException
                                          or ObjectDisposedException
                                          or System.Net.Sockets.SocketException
                                          or IOException)
            {
                throw new ChannelUnavailableException("douyin", $"抖音连接不可用：{ex.Message}", ex);
            }

            var timeout = TimeSpan.FromMilliseconds(Math.Max(1, _options.SendTimeoutMs));
            DouyinAck ack;
            try
            {
                ack = await completion.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new ChannelSendFailedException(
                    "douyin",
                    $"抖音发送超时：{_options.SendTimeoutMs}ms 内没收到 ack（第 {sequence}/{total} 帧）。");
            }

            if (!ack.Ok)
            {
                throw new ChannelSendFailedException(
                    "douyin",
                    $"抖音发送失败：{ack.Error ?? "sidecar 未给出原因"}"
                    + (string.IsNullOrWhiteSpace(ack.Code) ? string.Empty : $"（失败码 {ack.Code}）"));
            }

            // 把「这条是怎么发出去的」一并带回去（调用方按会话记账）
            delivery = string.Join(
                ",",
                new[]
                {
                    string.IsNullOrWhiteSpace(ack.Via) ? null : $"通道={ack.Via}",
                    ack.Status is null ? null : $"status={ack.Status}",
                    ack.Images is > 0 ? $"图片={ack.Images}" : null,
                }.Where(part => part is not null));

            if (!string.IsNullOrWhiteSpace(ack.Degraded))
            {
                // 发是发出去了，但**不是原样**：日志留痕 + 通知出口留给工具层（模型要知道少了什么）
                _logger.Warning("抖音发送降级：{Degraded}（第 {Sequence}/{Total} 帧）", ack.Degraded, sequence, total);
                return (ack.Degraded, delivery.Length == 0 ? null : delivery);
            }

            return (null, delivery.Length == 0 ? null : delivery);
        }
        finally
        {
            // 超时 / 成功 / 异常都清掉：pending 表不允许长垃圾
            _pendingAcks.TryRemove(requestId, out _);
        }
    }

    /// <summary>查询候选（<c>query.*</c> + <c>result</c> 配对）。</summary>
    private Task<DouyinQueryResult> QueryAsync(string type, string label, CancellationToken ct) =>
        QueryAsync(type, label, payload: null, _options.QueryTimeoutMs, ct);

    /// <summary>
    /// 带参数、可指定超时的查询（媒体请求用：下载 + 解码比查询慢得多，不能共用 <c>queryTimeoutMs</c>）。
    /// </summary>
    /// <param name="type">帧类型。</param>
    /// <param name="label">日志里怎么叫它（「好友」/「视频详情」）。</param>
    /// <param name="payload">业务参数；<c>null</c> = 只带 requestId。</param>
    /// <param name="timeoutMs">等 <c>result</c> 的上限（毫秒）。</param>
    /// <param name="ct">取消令牌。</param>
    private async Task<DouyinQueryResult> QueryAsync(
        string type,
        string label,
        System.Text.Json.Nodes.JsonObject? payload,
        int timeoutMs,
        CancellationToken ct,
        bool allowFailure = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var connection = RequireConnection();
        var requestId = NewRequestId();
        var completion = new TaskCompletionSource<DouyinQueryResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingResults[requestId] = completion;
        try
        {
            var json = payload is null
                ? DouyinProtocol.BuildQuery(type, requestId)
                : DouyinProtocol.BuildMediaRequest(type, requestId, payload);

            await connection.SendAsync(json, ct).ConfigureAwait(false);

            var effectiveTimeout = Math.Max(1, timeoutMs);
            var timeout = TimeSpan.FromMilliseconds(effectiveTimeout);
            DouyinQueryResult result;
            try
            {
                result = await completion.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"抖音{label}查询超时：{effectiveTimeout}ms 内没收到 result。");
            }

            if (!result.Ok && !allowFailure)
            {
                throw new InvalidOperationException(
                    $"抖音{label}查询失败：{result.Error ?? "sidecar 未给出原因"}");
            }

            return result;
        }
        finally
        {
            _pendingResults.TryRemove(requestId, out _);
        }
    }
}
