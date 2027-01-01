using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.CMake.Serialization;

namespace CMakeWorkflow.Performance;

internal static partial class ResourceBaseline
{
    private const int Warmup = 2;
    private const int Repeats = 7;

    internal static async Task RunAsync(string[] args)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(40));
        Console.CancelKeyPress += Cancel;
        try
        {
            await RunAsync(args, deadline);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }

        void Cancel(object? sender, ConsoleCancelEventArgs signal)
        {
            signal.Cancel = true;
            deadline.Cancel();
        }
    }

    private static async Task RunAsync(string[] args, CancellationTokenSource deadline)
    {
        if (args is not [("cli" or "host" or "real" or "profiling" or "perf-record" or "scheduler" or "durable" or "soak" or "churn"),
                string framework, string native, string output])
        {
            throw new ArgumentException("--baseline <cli|host|real|profiling|perf-record|scheduler|durable|soak|churn> FRAMEWORK_CLI NATIVE_CLI NEW_OUTPUT_DIRECTORY");
        }

        CancellationToken ct = deadline.Token;
        string destination = Path.GetFullPath(output);
        OptionDirectory.Create(destination);
        string scratch = Directory.CreateDirectory(Path.Combine(destination, "scratch")).FullName;
        string setup = Path.Combine(scratch, "fixture");
        IReadOnlyList<(string Name, string Path)> variants =
            [("framework-dependent", Path.GetFullPath(framework)), ("readytorun", Path.GetFullPath(native))];
        object provenance = await Measurement.ProvenanceAsync(
            Options.Parse(["--iterations", "7", "--warmup", "2"]), ct);
        await Campaign.WriteJsonAsync(Path.Combine(destination, "provenance.json"), new
        {
            environment = provenance,
            section = args[0],
            variants = await Task.WhenAll(variants.Select(async variant => new
            {
                variant.Name,
                variant.Path,
                sha256 = await CMakeWorkflow.Core.CommandExecution.Sha256Async(variant.Path, ct)
            })),
            filesystem = await Measurement.ProbeAsync("findmnt", ["-n", "-o", "FSTYPE,SOURCE", "-T", scratch], ct),
            load = OperatingSystem.IsLinux() ? await File.ReadAllTextAsync("/proc/loadavg", ct) : null,
            pageCache = "uncontrolled; each external command is a new process"
        }, ct);
        if (args[0] is "cli" or "real")
        {
            await PrepareFixtureAsync(setup, variants[1].Path, ct);
        }

        switch (args[0])
        {
            case "cli":
                await CliAsync(variants, destination, setup, ct);
                break;
            case "host":
                await HostAsync(variants, destination, ct);
                break;
            case "real":
                await RealAsync(variants, destination, setup, ct);
                break;
            case "profiling":
                await ProfilingAsync(variants, destination, ct);
                break;
            case "perf-record":
                await PerfRecordAsync(destination, ct);
                break;
            case "scheduler":
                await SchedulerAsync(destination, deadline);
                break;
            case "durable":
            case "soak":
                await DurableAsync(variants, destination, args[0] == "soak", deadline);
                break;
            case "churn":
                await Campaign.RunAsync(Options.Parse(["--mode", "host", "--host-mode", "readytorun", "--host",
                    variants[1].Path, "--nodes", "64", "--clients", "4", "--operations", "8",
                    "--iterations", "1", "--churn", "true", "--output", Path.Combine(destination, "readytorun-64")]), deadline);
                break;
            default:
                throw new InvalidOperationException("Unknown baseline section.");
        }
    }

    private static async Task SchedulerAsync(string output, CancellationTokenSource deadline)
    {
        foreach (int nodes in new[] { 1, 16, 64, 256, 1024, 4096 })
        {
            foreach (string topology in new[] { "Independent", "Chain", "Diamond", "Mixed" })
            {
                string directory = Path.Combine(output, FormattableString.Invariant($"{topology}-{nodes}"));
                string[] options =
                [
                    "--mode", "engine", "--topology", topology,
                    "--nodes", nodes.ToString(CultureInfo.InvariantCulture), "--iterations", "7", "--warmup", "2",
                    "--jobs", "4", "--resource-contention", topology == "Mixed" ? "true" : "false", "--output", directory
                ];
                await Campaign.RunAsync(Options.Parse(options), deadline);
            }

            string[] fresh =
            [
                "--mode", "storage", "--nodes", nodes.ToString(CultureInfo.InvariantCulture), "--iterations", "7",
                "--warmup", "2", "--output", Path.Combine(output, FormattableString.Invariant($"storage-{nodes}"))
            ];
            await Campaign.RunAsync(Options.Parse(fresh), deadline);
        }

        await Campaign.RunAsync(Options.Parse(["--mode", "storage", "--nodes", "1024", "--iterations", "7", "--warmup", "2",
            "--cache", "warm", "--output", Path.Combine(output, "storage-warm-1024")]), deadline);
    }

    private static async Task DurableAsync(IReadOnlyList<(string Name, string Path)> variants, string output, bool soak,
        CancellationTokenSource deadline)
    {
        foreach ((string runtime, string cli) in variants)
        {
            if (soak && runtime != "readytorun")
            {
                continue;
            }

            foreach (int nodes in soak ? [1] : new[] { 1, 16, 64, 256 })
            {
                string[] options =
                [
                    "--mode", "host", "--host-mode", runtime == "framework-dependent" ? "jit" : runtime, "--host", cli,
                    "--nodes", nodes.ToString(CultureInfo.InvariantCulture), "--iterations", soak ? "1" : "3",
                    "--warmup", soak ? "0" : "1", "--clients", soak ? "4" : "1", "--operations", soak ? "1000" : "1",
                    "--cache", "warm", "--reconnect", "true", "--output",
                    Path.Combine(output, FormattableString.Invariant($"{runtime}-{nodes}"))
                ];
                await Campaign.RunAsync(Options.Parse(options), deadline);
            }
        }
    }

    private static async Task CliAsync(IReadOnlyList<(string Name, string Path)> variants, string output, string root, CancellationToken ct)
    {
        List<object> samples = [];
        string manifest = Path.Combine(root, "workflow.json");
        string history = Path.Combine(root, "history.sqlite");
        string catalog = Path.Combine(root, "catalog");
        string requirements = Path.Combine(root, "requirements.json");
        await File.WriteAllTextAsync(requirements, """{"schemaVersion":1,"toolProfiles":["native"]}""", ct);
        await VerifyAsync(variants[1].Path,
            ["workspace", "--catalog", catalog, "create", "baseline", "--tenant", Guid.NewGuid().ToString(),
                "--owner", Guid.NewGuid().ToString(), "--operation", Guid.NewGuid().ToString()], root, ct);
        string run = Directory.GetDirectories(Path.Combine(root, "evidence")).Single();
        (string Name, string[] Args)[] commands =
        [
            ("help", ["--help"]), ("version", ["--version"]), ("environment-plan", ["env", "plan", requirements, "--json"]),
            ("workspace-list", ["workspace", "--catalog", catalog, "list"]),
            ("workflow-plan", ["workflow", "plan", manifest, "--json"]),
            ("history-runs", ["history", "runs", "--db", history, "--json"]),
            ("artifact-report", ["workflow", "report", run, "--json"])
        ];
        for (int round = -Warmup; round < Repeats; round++)
        {
            foreach ((string name, string[] command) in commands)
            {
                foreach ((string runtime, string cli) in round % 2 == 0 ? variants : variants.Reverse())
                {
                    CommandSample sample = await MeasureCommandAsync(cli, command, root, ct);
                    bool usage = sample.ExitStatus == 2 && name is "help" or "version";
                    if (sample.ExitStatus != 0 && !usage)
                    {
                        throw new InvalidDataException($"{runtime} {name} returned {sample.ExitStatus}: {sample.Diagnostic}");
                    }
                    if (round >= 0)
                    {
                        samples.Add(new { runtime, name, round, sample });
                    }
                }
            }
        }

        await Campaign.WriteJsonAsync(Path.Combine(output, "cli.json"), samples, ct);
    }

    private static async Task PrepareFixtureAsync(string root, string cli, CancellationToken ct)
    {
        _ = Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "CMakeLists.txt"), """
            cmake_minimum_required(VERSION 3.26)
            project(resource_baseline CXX)
            enable_testing()
            add_executable(work main.cpp)
            add_test(NAME work COMMAND work)
            """, ct);
        await File.WriteAllTextAsync(Path.Combine(root, "main.cpp"), """
            #include <cstdio>
            int main() { std::puts("baseline workload executed"); }
            """, ct);
        string build = Path.Combine(root, "build");
        string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
        await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
        await VerifyAsync("cmake", ["-G", "Ninja", "-S", root, "-B", build, "-DCMAKE_BUILD_TYPE=Release"], root, ct);
        await VerifyAsync("ninja", ["-C", build], root, ct);
        Workload workload = Options.Parse(["--nodes", "16"]).Workload;
        string manifest = Path.Combine(root, "workflow.json");
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(SyntheticDag.Generate(workload).Document(build),
            WorkflowJson.Default.WorkflowDocument), ct);
        await VerifyAsync(cli, ["workflow", "run", manifest, "--results-dir", Path.Combine(root, "evidence"),
            "--history-db", Path.Combine(root, "history.sqlite")], root, ct);
    }

    private static async Task VerifyAsync(string file, string[] arguments, string root, CancellationToken ct)
    {
        (int exit, _, string stderr) = await Measurement.CommandAsync(file, arguments, ct, root);
        if (exit != 0)
        {
            throw new InvalidDataException(file + " " + string.Join(' ', arguments) + " failed: " + stderr);
        }
    }

    private static async Task<CommandSample> MeasureCommandAsync(string executable, string[] arguments, string root,
        CancellationToken ct)
    {
        string metrics = Path.Combine(root, "measurement.time");
        bool haveTime = OperatingSystem.IsLinux() && File.Exists("/usr/bin/time");
        string[] command = haveTime
            ? ["-o", metrics, "-f", "%U %S %M %R %F %x", executable, .. arguments] : arguments;
        long start = Stopwatch.GetTimestamp();
        (int exit, string stdout, string stderr) = await Measurement.CommandAsync(
            haveTime ? "/usr/bin/time" : executable, command, ct, root);
        double wall = Measurement.ElapsedMs(start);
        string[] values = haveTime
            ? (await File.ReadAllTextAsync(metrics, ct)).Trim().Split('\n')[^1].Split(' ') : [];
        CultureInfo invariant = CultureInfo.InvariantCulture;
        return new(executable, arguments, wall, exit, Encoding.UTF8.GetByteCount(stdout), Encoding.UTF8.GetByteCount(stderr),
            haveTime ? double.Parse(values[0], invariant) * 1000 : null,
            haveTime ? double.Parse(values[1], invariant) * 1000 : null,
            haveTime ? long.Parse(values[2], invariant) * 1024 : null,
            haveTime ? long.Parse(values[3], invariant) : null, haveTime ? long.Parse(values[4], invariant) : null,
            exit != 0 ? stderr[..Math.Min(stderr.Length, 200)] : null);
    }

    private sealed record CommandSample(string Executable, string[] Arguments, double WallMs, int ExitStatus,
        int StdoutBytes, int StderrBytes, double? UserMs, double? KernelMs, long? WaitedPeakRssBytes,
        long? MinorFaults, long? MajorFaults, string? Diagnostic);
}
