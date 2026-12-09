using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace HotReloadServer;

/// <summary>
/// Coordinates file-system change notifications and distributes hot-reload messages to
/// connected browser clients. Each subscriber receives messages through an independent,
/// bounded channel so a slow or disconnected client cannot delay file watching or other
/// subscribers. When a client falls behind, its oldest pending notification is discarded
/// in favor of the most recent state, which is the state relevant to a browser reload.
/// </summary>
/// <remarks>
/// The service owns the lifetime of the configured <see cref="FileWatcher"/>. Paths emitted
/// by the watcher are converted to root-relative browser paths; changes outside the watched
/// root are ignored. Duplicate paths in a watcher batch are removed and the remaining paths
/// are sorted to produce stable messages. A batch may contain no paths when it requests a
/// full reload. Stopping the service stops the watcher and completes every client channel,
/// while disposal also detaches event handlers and releases the watcher itself.
/// </remarks>
public sealed class HotReloadService : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, Channel<HotReloadMessage>> _clients = new();
    private readonly FileWatcher _watcher;
    private readonly ILogger<HotReloadService> _logger;
    private readonly HotReloadOptions _options;

    public HotReloadService(IOptions<HotReloadOptions> options,
                            FileWatcher watcher,
                            ILogger<HotReloadService> logger)
    {
        _logger = logger;
        _options = options.Value;

        _watcher = watcher;
        _watcher.Changed += OnFilesChanged;
        _watcher.Error += OnWatcherError;
    }

    public string RootPath => _options.WatchPath;

    public HotReloadSubscription Subscribe()
    {
        var id = Guid.NewGuid();

        var channel = Channel.CreateBounded<HotReloadMessage>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _clients[id] = channel;

        return new HotReloadSubscription(channel.Reader, () => RemoveClient(id));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _watcher.Start();
            _logger.LogInformation("Watching {RootPath} for hot reload", _options.WatchPath);
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        finally
        {
            _watcher.Stop();
            foreach (var id in _clients.Keys) RemoveClient(id);
        }
    }

    private void OnFilesChanged(object? sender, FileWatcherChangedEventArgs e)
    {
        var paths = e.Paths.Select(ToBrowserPath)
                           .Where(path => path is not null)
                           .Cast<string>()
                           .Distinct(StringComparer.Ordinal)
                           .Order(StringComparer.Ordinal)
                           .ToArray();

        if (paths.Length == 0 && !e.RequiresFullReload)
        {
            return;
        }

        var message = new HotReloadMessage(paths, e.RequiresFullReload);

        foreach (var client in _clients.Values)
        {
            client.Writer.TryWrite(message);
        }
    }

    private string? ToBrowserPath(string absolutePath)
    {
        var relativePath = Path.GetRelativePath(_options.WatchPath, absolutePath);

        if (relativePath == ".." || relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            return null;
        }

        return '/' + relativePath.Replace(Path.DirectorySeparatorChar, '/');
    }

    private void OnWatcherError(object? sender, ErrorEventArgs e) => _logger.LogError(e.GetException(), "File watcher error");
    private void RemoveClient(Guid id)
    {
        if (_clients.TryRemove(id, out var channel)) channel.Writer.TryComplete();
    }

    public override void Dispose()
    {
        base.Dispose();
        _watcher.Changed -= OnFilesChanged;
        _watcher.Error -= OnWatcherError;
        _watcher.Dispose();
    }
}
