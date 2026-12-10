namespace CMakeWorkflow.Profiling.Analysis;

internal sealed class PerfOfflineSymbols : IDisposable
{
    private readonly DirectoryInfo staging;

    internal PerfOfflineSymbols(string root)
    {
        string full = Path.GetFullPath(root);
        if (!OperatingSystem.IsLinux() || !Directory.Exists(full) || full.Contains(',', StringComparison.Ordinal))
        {
            throw new ArgumentException("Expected an existing Linux symbol root with no comma.", nameof(root));
        }

        Root = full;
        staging = Directory.CreateTempSubdirectory("cmw-perf-symbols-");
    }

    internal string Root { get; }
    internal IReadOnlyDictionary<string, string?> Environment { get; } = new Dictionary<string, string?>
    {
        ["DEBUGINFOD_URLS"] = "",
        ["PERF_CONFIG"] = "/dev/null",
        ["LC_ALL"] = "C"
    };

    internal string[] Arguments(string[] arguments) =>
        ["--buildid-dir", staging.FullName, .. arguments, "--symfs", Root];

    public void Dispose() => staging.Delete(recursive: true);
}
