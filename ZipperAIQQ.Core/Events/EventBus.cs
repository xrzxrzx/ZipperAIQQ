using Serilog;
using System.Collections.Concurrent;
using ZipperAIQQ.Core.Events.EventChannel;

namespace ZipperAIQQ.Core.Events;

public class EventBus : IEventBus
{
    ILogger _logger;
    bool _disposed = false;

    static readonly IDisposable EmptyIDisposable = new EmptyDisposable();
    sealed class EmptyDisposable : IDisposable { public void Dispose() { } }

    private ConcurrentDictionary<Type, EventChannelBase> _eventChannels = new ConcurrentDictionary<Type, EventChannelBase>();

    public EventBus(ILogger logger)
    {
        _logger = logger;
    }

    public IDisposable Subscribe<T>(Action<T> handler) where T : class
    {
        return Subscribe(null, handler);
    }

    public IDisposable Subscribe<T>(object? subscriber, Action<T> handler) where T : class
    {
        if (_disposed)
            return EmptyIDisposable;

        if(handler == null)
        {
            ArgumentNullException ex = new ArgumentNullException(nameof(handler));
            _logger.Error(ex, "订阅 handler 为空");
            throw ex;
        }

        if(_eventChannels.GetOrAdd(typeof(T), _ => new EventChannel<T>(_logger)) is not EventChannel<T> channel)
        {
            _logger.Error("创建事件通道失败，类型: {TypeName}", typeof(T).Name);
            throw new InvalidOperationException($"创建事件通道失败，类型: {typeof(T).Name}");
        }

        return channel.Add(subscriber, handler);
    }

    public void Publish<T>(in T @event) where T : class
    {
        if (_disposed)
            return;

        if(_eventChannels.TryGetValue(typeof(T), out var channel))
        {
            (channel as EventChannel<T>)?.Publish(@event);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (var channel in _eventChannels.Values)
        {
            channel.Dispose();
        }
        _eventChannels.Clear();
    }
}
