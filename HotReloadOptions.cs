namespace HotReloadServer;

public sealed class HotReloadOptions
{
    public const string SectionName = "HotReload";
    public string RootPath { get; set; } = ".";
    public bool IncludeSubdirectories { get; set; } = true;
    public int DebounceMilliseconds { get; set; } = 100;
    public string[] Extensions { get; set; } = [".html", ".htm", ".css", ".js", ".mjs"];

    internal string WatchPath { get; set; } = default!;

}
