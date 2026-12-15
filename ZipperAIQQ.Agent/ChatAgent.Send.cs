using System.Diagnostics;
using Microsoft.Extensions.AI;
using ZipperAIQQ.Agent.Events;
using ZipperAIQQ.Agent.Llm;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Core.Time;
using ZipperAIQQ.Storage.Metrics;

namespace ZipperAIQQ.Agent;

public sealed partial class ChatAgent
{
    /// <summary>发 Agent 事件；订阅方抛异常不能反过来影响对话。</summary>
    private void PublishEvent<T>(T evt) where T : AgentEvent
    {
        try
        {
            _events.Publish(evt);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Agent 事件发布失败：{Event}", typeof(T).Name);
        }
    }

    /// <summary>
    /// 一次模型调用 + 指标落库（耗时 / token）。
    /// </summary>
    /// <param name="metricKind">
    /// 指标分类：正常调用记 <c>llm.call</c>，漂移纠正的重试记 <c>llm.retry</c> ——
    /// 分开记才能看出「因为漂移多烧了多少次调用」。
    /// </param>
    private async Task<ChatResponse> CallLlmAsync(
        List<ChatMessage> messages,
        ChatOptions options,
        string metricKind,
        CancellationToken ct)
    {
        using var llmActivity = AgentTelemetry.Source.StartActivity("llm.call");
        llmActivity?.SetTag("llm.message.count", messages.Count);
        llmActivity?.SetTag("llm.kind", metricKind);

        var sw = Stopwatch.StartNew();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _options.LlmTimeoutSeconds)));

        ChatResponse response;
        try
        {
            response = await _clients.Current.GetResponseAsync(messages, options, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            sw.Stop();
            throw new LlmTimeoutException(Math.Max(10, _options.LlmTimeoutSeconds));
        }

        sw.Stop();

        llmActivity?.SetTag("llm.elapsed.ms", sw.ElapsedMilliseconds);
        llmActivity?.SetStatus(ActivityStatusCode.Ok);
        llmActivity?.SetTag("llm.input.tokens", response.Usage?.InputTokenCount);
        llmActivity?.SetTag("llm.output.tokens", response.Usage?.OutputTokenCount);

        // token 用量与耗时落库 —— 客户端要能看「哪类调用最慢 / token 烧多快 / 缓存命中多少」
        await _metrics.RecordAsync(new MetricEntry(
            SessionId,
            metricKind,
            sw.Elapsed.TotalMilliseconds,
            response.Usage?.InputTokenCount,
            response.Usage?.OutputTokenCount,
            response.Usage?.CachedInputTokenCount), ct).ConfigureAwait(false);

        return response;
    }

    /// <summary>
    /// 记一次「模型调用失败」。
    /// </summary>
    /// <remarks>
    /// 旧实现只写日志、不落指标 —— 于是「失败了多少次」在数据页永远看不见，
    /// 事故复盘只能翻日志。分类结果（<see cref="FailureKind"/>）也一并写日志，
    /// 方便区分「模型 5xx」和「报文被拒」。
    /// </remarks>
    /// <summary>记一条无 token 的指标（观测失败不影响功能）。</summary>
    private async Task RecordMetricAsync(string kind, double value)
    {
        try
        {
            await _metrics
                .RecordAsync(new MetricEntry(SessionId, kind, value))
                .ConfigureAwait(false);
        }
        catch
        {
            // 指标是观测
        }
    }

    private async Task RecordLlmFailureAsync(Exception exception)
    {
        var kind = SendFailureClassifier.Classify(exception);
        _logger.Warning("模型调用失败归类：{Kind}（会话 {SessionId}）", kind, SessionId);

        try
        {
            await _metrics
                .RecordAsync(new MetricEntry(SessionId, "llm.fail", 0), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "记录模型失败指标失败（会话 {SessionId}）", SessionId);
        }
    }

    /// <summary>
    /// 发送一条消息并落库（降级路径用）。
    /// </summary>
    /// <returns>是否成功发出；落库失败只记日志，不改变「已经发出去」这个事实。</returns>
    private async Task<bool> TrySendAsync(
        ChatRef chat,
        IReadOnlyList<MessageSegment> segments,
        CancellationToken ct)
    {
        var outgoing = new OutgoingMessage
        {
            Chat = chat,
            Segments = segments,
        };

        try
        {
            await _channel.SendAsync(outgoing, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "发送失败（会话 {SessionId}）", SessionId);
            return false;
        }

        try
        {
            await _store.AppendOutgoingAsync(
                outgoing,
                _channel.SelfIdFor(outgoing.Chat.Platform) ?? _options.SelfId ?? BotUserId,
                BeijingTime.Now,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 已发出，落库失败不改变事实
            _logger.Warning(ex, "落库失败（会话 {SessionId}）", SessionId);
        }

        return true;
    }
}
