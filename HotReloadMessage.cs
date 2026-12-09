namespace HotReloadServer;

public sealed record HotReloadMessage(IReadOnlyCollection<string> Paths, bool Reload = false);
