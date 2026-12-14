using System;

namespace ZipperAIQQ.Core.Events.EventChannel
{
    internal abstract class EventChannelBase : IDisposable
    {
        public abstract void Dispose();
    }
}
