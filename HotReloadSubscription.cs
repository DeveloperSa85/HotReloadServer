using System.Threading.Channels;

namespace HotReloadServer;

public sealed class HotReloadSubscription : IDisposable
{
    private readonly Action _unsubscribe;
    private int _disposed;
    
    internal HotReloadSubscription(ChannelReader<HotReloadMessage> reader, Action unsubscribe)
    {
        Reader = reader;
        _unsubscribe = unsubscribe;
    }

    public ChannelReader<HotReloadMessage> Reader { get; }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _unsubscribe();
    }
}
