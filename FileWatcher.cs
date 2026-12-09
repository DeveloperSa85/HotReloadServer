using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace HotReloadServer;

public sealed class FileWatcher : IDisposable
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly object _sync = new();
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _debounceTimer;
    private readonly HashSet<string> _changedPaths = [with(PathComparer)];
    private readonly ILogger<FileWatcher> _logger;
    private long _lastChangeTimestamp;
    private bool _requiresFullReload;
    private bool _isRunning;
    private bool _disposed;
    private readonly HotReloadOptions _options;

    public FileWatcher(IOptions<HotReloadOptions> options, ILogger<FileWatcher> logger)
    {
        _options = options.Value;
        _logger = logger;

        // A single timer combines bursts of filesystem notifications into one reload event.
        _debounceTimer = new Timer(FlushChanges, null, Timeout.Infinite, Timeout.Infinite);

        _watcher = new FileSystemWatcher(_options.WatchPath)
        {
            IncludeSubdirectories = _options.IncludeSubdirectories,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };

        var filters = (_options.Extensions ?? [])
            .Where(extension => !string.IsNullOrWhiteSpace(extension))
            .Select(extension => extension.StartsWith('.') ? $"*{extension}" : $"*.{extension}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var filter in filters.Length == 0 ? ["*.*"] : filters)
            _watcher.Filters.Add(filter);

        _watcher.Changed += OnChanged;
        _watcher.Created += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnError;

        _logger.LogInformation("File watcher configured for {Path} with filters {Filters}, subdirectories: {IncludeSubdirectories}, debounce: {DebounceMilliseconds} ms",
            _watcher.Path, _watcher.Filters, _options.IncludeSubdirectories, _options.DebounceMilliseconds);
    }

    public int DebounceMilliseconds => _options.DebounceMilliseconds;
    public event EventHandler<FileWatcherChangedEventArgs>? Changed;
    public event EventHandler<ErrorEventArgs>? Error;

    public void Start()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_isRunning) return;
            _isRunning = true;
            _watcher.EnableRaisingEvents = true;
            _logger.LogInformation("File watcher started for {Path}", _watcher.Path);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (!_isRunning) return;
            _isRunning = false;
            _watcher.EnableRaisingEvents = false;
            ResetPendingChanges();
            _logger.LogInformation("File watcher stopped for {Path}", _watcher.Path);
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        _logger.LogInformation("File watcher detected change: {ChangeType} {Path}", e.ChangeType, e.FullPath);
        QueuePaths(e.FullPath);
    }
    
    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        _logger.LogInformation("File watcher detected rename: {OldPath} -> {NewPath}", e.OldFullPath, e.FullPath);
        QueuePaths(e.OldFullPath, e.FullPath);
    }

    private void QueuePaths(params string[] paths)
    {
        lock (_sync)
        {
            if (_disposed || !_isRunning) return;

            foreach (var path in paths)
            {
                _changedPaths.Add(path);
            }

            _lastChangeTimestamp = Stopwatch.GetTimestamp();

            // Restarting the timer ensures a continuously changing file is reported only after it settles.
            _debounceTimer.Change(DebounceMilliseconds, Timeout.Infinite);

            _logger.LogInformation("Queued {PathCount} path(s); {PendingCount} unique change(s) are pending", paths.Length, _changedPaths.Count);
        }
    }

    private void FlushChanges(object? state)
    {
        lock (_sync)
        {
            if (_disposed || !_isRunning || (_changedPaths.Count == 0 && !_requiresFullReload))
            {
                return;
            }

            var elapsed = Stopwatch.GetElapsedTime(_lastChangeTimestamp);
            var debounce = TimeSpan.FromMilliseconds(DebounceMilliseconds);

            if (elapsed < debounce)
            {
                // A newer notification arrived while this callback was being scheduled; wait out the remainder.
                _debounceTimer.Change(Math.Max(1, (int)Math.Ceiling((debounce - elapsed).TotalMilliseconds)), Timeout.Infinite);
                return;
            }

            var paths = _changedPaths.ToArray();

            ResetPendingChanges();
            
            _logger.LogInformation("Publishing {PathCount} changed path(s); full reload required: {RequiresFullReload}", paths.Length, _requiresFullReload);
            
            Changed?.Invoke(this, new FileWatcherChangedEventArgs(paths, _requiresFullReload));
        }
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        lock (_sync)
        {
            if (_disposed || !_isRunning) return;
            if (e.GetException() is InternalBufferOverflowException)
            {
                // Some native notifications were lost, so consumers must rescan/reload everything.
                _requiresFullReload = true;
                _lastChangeTimestamp = Stopwatch.GetTimestamp();
                _debounceTimer.Change(DebounceMilliseconds, Timeout.Infinite);
                _logger.LogWarning(e.GetException(), "File watcher buffer overflowed for {Path}; scheduling a full reload", _watcher.Path);
            }
            else
            {
                _logger.LogError(e.GetException(), "File watcher failed for {Path}", _watcher.Path);
            }
            Error?.Invoke(this, e);
        }
    }

    private void ResetPendingChanges()
    {
        _changedPaths.Clear();
        _requiresFullReload = false;
        _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(FileWatcher));
        }

    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _isRunning = false;
            _watcher.EnableRaisingEvents = false;
            ResetPendingChanges();
            _watcher.Dispose();
            _debounceTimer.Dispose();

            _logger.LogInformation("File watcher disposed for {Path}", _watcher.Path);
        }
    }
}