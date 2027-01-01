using System.Globalization;
using CMakeWorkflow.Client.Transport;

namespace CMakeWorkflow.Performance;

internal sealed record Options(string Profile, string Mode, string Output, Workload Workload, int? Nodes,
    int Iterations, int Warmup, int Timeout, string? Host, string? Worker, string? HostMode, string Cache,
    int Clients, int Operations, int RssLimitMb, bool Reconnect, bool Restart, string ProfilerMode,
    SshHostOptions? Ssh, string? RemoteBuild, bool Churn)
{
    internal string? ScratchRoot { get; init; }

    internal int RpcProbes { get; init; }

    private static readonly string[] AllKinds = ["engine", "storage", "host", "process"];

    internal static Options Parse(string[] args)
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length || !args[i].StartsWith("--", StringComparison.Ordinal) ||
                !values.TryAdd(args[i][2..], args[i + 1]))
            {
                throw new ArgumentException("Use unique --option value pairs.");
            }
        }

        string? Take(string name) => values.Remove(name, out string? value) ? value : null;
        int? Number(string name) => Take(name) is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : null;
        bool Flag(string name) => Take(name) is { } value && bool.Parse(value);

        string profile = Take("profile") ?? "smoke";
        string mode = Take("mode") ?? (profile == "profiling" ? "engine" : "all");
        string output = Path.GetFullPath(Take("output") ?? Path.Combine("out", "performance", Guid.NewGuid().ToString("N")));
        string? scratchRoot = Take("scratch-root");
        int? nodes = Number("nodes");
        int jobs = Number("jobs") ?? 4;
        int seed = Number("seed") ?? 42;
        Topology topology = Enum.Parse<Topology>(Take("topology") ?? "Independent", ignoreCase: true);
        Workload workload = new(topology, nodes ?? 10, seed, jobs, Number("edges"),
            Take("density") is { } density ? double.Parse(density, CultureInfo.InvariantCulture) : null,
            Number("depth") ?? 8, Number("max-fan-in") ?? int.MaxValue, Number("max-fan-out") ?? int.MaxValue,
            Number("duration-ms") ?? 0, Number("payload") ?? 0, Number("fail-every") ?? 0,
            Number("cancel-after"), Number("artifacts") ?? 0, Number("artifact-bytes") ?? 0,
            Number("edge-budget") ?? 2_000_000, Flag("allow-large"), Flag("resource-contention"));
        int iterations = Number("iterations") ?? (profile is "smoke" or "profiling" or "stress" ? 1 : 5);
        int warmup = Number("warmup") ?? (profile is "smoke" or "profiling" or "stress" ? 0 : 1);
        int timeout = Number("timeout") ?? (profile is "extended" or "stress" ? 1800 : 300);
        string? host = Take("host");
        string? worker = Take("worker");
        string? hostMode = Take("host-mode");
        string cache = Take("cache") ?? "fresh";
        int clients = Number("clients") ?? 1;
        int operations = Number("operations") ?? 1;
        int rss = Number("rss-limit-mb") ?? 0;
        bool reconnect = Flag("reconnect");
        bool restart = Flag("restart");
        bool churn = Flag("churn");
        string? scratch = Take("scratch");
        int rpcProbes = Number("rpc-probes") ?? 0;
        string profilerMode = Take("profiler-mode") ?? "cpu";

        string? destination = Take("ssh-destination");
        string? endpoint = Take("ssh-endpoint");
        string? workspace = Take("ssh-workspace");
        string? remoteBuild = Take("ssh-build-dir");
        string remoteExecutable = Take("ssh-cli") ?? "cmakeworkflow";
        SshHostOptions? ssh = destination is not null && endpoint is not null && workspace is not null
            ? new(destination, endpoint, workspace) { RemoteExecutable = remoteExecutable } : null;

        if (values.Count != 0)
        {
            throw new ArgumentException("Unknown option(s): " + string.Join(", ", values.Keys));
        }

        if (scratch is not null && scratchRoot is not null)
        {
            throw new ArgumentException("Use only one of --scratch and --scratch-root.");
        }

        scratch = scratch is null ? null : Path.GetFullPath(scratch);
        if (scratch is not null && !Directory.Exists(scratch))
        {
            throw new ArgumentException("The scratch root must be an existing directory.");
        }

        workload.Validate();
        return !Enum.IsDefined(topology) || profile is not ("smoke" or "standard" or "extended" or "stress" or "profiling") ||
            mode is not ("engine" or "process" or "host" or "storage" or "all" or "ssh") ||
            (profile == "profiling" && mode is not ("engine" or "process" or "host")) ||
            (profile == "stress" && mode is not ("engine" or "all")) ||
            (mode == "process" && worker is null) || (mode == "host" && host is null) ||
            ((host is not null || mode == "ssh") && hostMode is not ("jit" or "nativeaot" or "readytorun")) ||
            (mode == "ssh" && (ssh is null || remoteBuild is null || !remoteBuild.StartsWith('/') ||
                !ssh.Workspace.StartsWith('/') || restart || rss != 0 || clients != 1)) ||
            ((mode is "host" or "ssh" || (mode == "all" && host is not null)) && (workload.DurationMs != 0 || workload.PayloadBytes != 0 ||
                workload.FailEvery != 0 || workload.CancelAfter.HasValue || workload.Artifacts != 0)) ||
            cache is not ("fresh" or "warm") || clients is < 1 or > 16 || operations < clients || operations > 2000 ||
            jobs * clients > 64 || iterations is < 1 or > 100 || warmup is < 0 or > 20 || timeout is < 1 or > 86400 ||
            rss < 0 || (churn && mode != "host") || rpcProbes is < 0 or > 1000 ||
            (rpcProbes > 0 && (mode != "host" || churn)) || (mode == "process" && nodes > 10_000 && !workload.AllowLarge)
            ? throw new ArgumentException("Invalid campaign configuration or missing executable/runtime mode.")
            : new(profile, mode, output, workload, nodes, iterations, warmup, timeout,
            host is null ? null : Path.GetFullPath(host), worker is null ? null : Path.GetFullPath(worker),
                hostMode, cache, clients, operations, rss, reconnect, restart, profilerMode, ssh, remoteBuild, churn)
            {
                ScratchRoot = scratchRoot is null ? scratch : Path.GetFullPath(scratchRoot),
                RpcProbes = rpcProbes
            };
    }

    internal IEnumerable<(string Kind, Workload Spec)> Cases()
    {
        string[] kinds = Mode == "all"
            ? [.. AllKinds.Where(kind =>
                (kind != "host" || Host is not null) && (kind != "process" || Worker is not null) &&
                (Profile != "stress" || kind == "engine"))]
            : [Mode];
        foreach (string kind in kinds)
        {
            int[] sizes = Nodes.HasValue ? [Nodes.Value] : (Profile, kind) switch
            {
                ("stress", _) => [50_000, 100_000],
                ("standard", "process") => [100, 1000],
                ("extended", "process") => [100, 1000, 10_000],
                ("extended", "host" or "ssh") => [100, 1000],
                ("extended", _) => [100, 1000, 10_000],
                ("standard", _) => [10, 100, 1000],
                _ => [10]
            };
            foreach (int size in sizes)
            {
                yield return kind == "process" && size > 10_000 && !Workload.AllowLarge
                    ? throw new ArgumentException("More than 10,000 workers requires --allow-large true.")
                    : (kind, Workload with { Nodes = size });
            }
        }
    }
}
