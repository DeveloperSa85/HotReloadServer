namespace HotReloadServer;

public sealed class FileWatcherChangedEventArgs(IReadOnlyCollection<string> paths,
                                                bool requiresFullReload = false) : EventArgs
{
    public IReadOnlyCollection<string> Paths { get; } = paths ?? throw new ArgumentNullException(nameof(paths));
    public bool RequiresFullReload { get; } = requiresFullReload;
}
