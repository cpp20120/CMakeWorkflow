using System.Diagnostics;
using System.Text.Json;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Performance;

internal static partial class ResourceBaseline
{
    private static async Task RealAsync(IReadOnlyList<(string Name, string Path)> variants, string output, string root, CancellationToken ct)
    {
        List<object> samples = [];
        string build = Path.Combine(root, "build");
        string configured = Path.Combine(root, "reconfigured");
        string source = Path.Combine(root, "main.cpp");
        string code = await File.ReadAllTextAsync(source, ct);
        string executable = Path.Combine(build, OperatingSystem.IsWindows() ? "work.exe" : "work");
        await File.WriteAllTextAsync(Path.Combine(root, "CMakePresets.json"), """
            {"version":6,"configurePresets":[{"name":"baseline","generator":"Ninja","binaryDir":"${sourceDir}/reconfigured",
             "cacheVariables":{"CMAKE_BUILD_TYPE":"Release"}}]}
            """, ct);
        string configure = await ManifestAsync("configure", new()
        {
            SourceDirectory = root,
            BuildDirectory = configured,
            ConfigurePreset = "baseline"
        });
        string test = await ManifestAsync("ctest", new()
        {
            BuildDirectory = build,
            Mode = "adopt",
            ProvenancePolicy = "allowUnverified"
        });
        string benchmark = Path.Combine(root, "benchmark.json");
        await VerifyAsync(variants[1].Path,
            ["workflow", "generate", "benchmark", "--build-dir", build, "--target", "work",
                "--repeats", "3", "--timeout-seconds", "10", "--output", benchmark], root, ct);
        string history = Path.Combine(root, "real-history.sqlite");
        string reports = Path.Combine(root, "real-results");
        IReadOnlyList<(string Name, string Path)> modes = [("direct", ""), .. variants];
        string[] stages = ["configure", "clean-build", "incremental-build", "no-op-build", "ctest", "native-invocation", "benchmark-3"];
        for (int round = -Warmup; round < Repeats; round++)
        {
            foreach (string stage in stages)
            {
                foreach ((string runtime, string cli) in round % 2 == 0 ? modes : modes.Reverse())
                {
                    if (stage == "configure" && Directory.Exists(configured))
                    {
                        Directory.Delete(configured, recursive: true);
                    }
                    if (stage == "clean-build")
                    {
                        await VerifyAsync("ninja", ["-C", build, "-t", "clean"], root, ct);
                    }
                    if (stage == "incremental-build")
                    {
                        await File.AppendAllTextAsync(source, "\n// Incremental baseline change", ct);
                    }

                    bool direct = runtime == "direct";
                    (string Tool, string[] Command) invocation = (stage, direct) switch
                    {
                        ("configure", true) => ("cmake", ["--preset", "baseline"]),
                        ("configure", false) => (cli, ["workflow", "run", configure, "--results-dir", reports, "--no-history"]),
                        ("ctest", true) => ("ctest", ["--test-dir", build, "--output-on-failure"]),
                        ("ctest", false) => (cli, ["workflow", "run", test, "--results-dir", reports, "--history-db", history]),
                        ("native-invocation", true) => (executable, []),
                        ("native-invocation", false) => (cli, ["target", "run", "--build-dir", build, "--target", "work"]),
                        ("benchmark-3", true) => (executable, []),
                        ("benchmark-3", false) => (cli, ["workflow", "run", benchmark, "--results-dir", reports, "--history-db", history]),
                        (_, true) => ("cmake", ["--build", build, "--target", "work"]),
                        _ => (cli, ["target", "build", "--build-dir", build, "--target", "work"])
                    };
                    CommandSample sample = stage == "benchmark-3" && direct
                        ? await DirectBenchmarkAsync(executable, root, ct)
                        : await MeasureCommandAsync(invocation.Tool, invocation.Command, root, ct);
                    if (sample.ExitStatus != 0)
                    {
                        throw new InvalidDataException($"{runtime} {stage} returned {sample.ExitStatus}: {sample.Diagnostic}");
                    }
                    if (round >= 0)
                    {
                        samples.Add(new { stage, runtime, round, sample });
                    }
                }
            }

            await File.WriteAllTextAsync(source, code, ct);
            await VerifyAsync("cmake", ["--build", build, "--target", "work"], root, ct);
            await Campaign.WriteJsonAsync(Path.Combine(output, "real.json"), samples, ct);
        }

        List<object> treeSamples = [];
        foreach ((string runtime, string cli) in modes)
        {
            await VerifyAsync("ninja", ["-C", build, "-t", "clean"], root, ct);
            (string Tool, string[] Arguments) invocation = runtime == "direct"
                ? ("cmake", ["--build", build, "--target", "work"])
                : (cli, ["target", "build", "--build-dir", build, "--target", "work"]);
            long timer = Stopwatch.GetTimestamp();
            using Process process = Process.Start(Measurement.StartInfo(invocation.Tool, invocation.Arguments, root))
                ?? throw new IOException("Unable to start the build size diagnostic.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
            try
            {
                List<object> points = [];
                while (!process.HasExited)
                {
                    points.Add(ReadHostPoint(process, timer));
                    await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
                }

                treeSamples.Add(new
                {
                    runtime,
                    invocation,
                    points,
                    exitStatus = process.ExitCode,
                    outputCharacters = (await stdout).Length,
                    errorCharacters = (await stderr).Length
                });
            }
            finally
            {
                await Measurement.StopAsync(process);
            }
        }

        await Campaign.WriteJsonAsync(Path.Combine(output, "real-process-tree.json"), treeSamples, ct);

        async Task<string> ManifestAsync(string kind, WorkflowContext context)
        {
            WorkflowDocument document = new()
            {
                SchemaVersion = 2,
                Contexts = new(StringComparer.Ordinal) { ["bench"] = context },
                Nodes = [new WorkflowNode { Id = "checked", Kind = kind, Context = "bench" }]
            };
            if (kind == "ctest")
            {
                document.Nodes.Insert(0, new() { Id = "build_work", Kind = "build", Context = "bench", Target = "work" });
                document.Nodes[1].DependsOn.Add("build_work");
            }
            string path = Path.Combine(root, kind + ".json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(document, WorkflowJson.Default.WorkflowDocument), ct);
            return path;
        }
    }

    private static async Task<CommandSample> DirectBenchmarkAsync(string executable, string root, CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        CommandSample[] runs = new CommandSample[3];
        for (int i = 0; i < runs.Length; i++)
        {
            runs[i] = await MeasureCommandAsync(executable, [], root, ct);
        }

        return runs[0] with
        {
            WallMs = Measurement.ElapsedMs(start),
            ExitStatus = runs.Max(run => run.ExitStatus),
            StdoutBytes = runs.Sum(run => run.StdoutBytes),
            StderrBytes = runs.Sum(run => run.StderrBytes),
            UserMs = runs[0].UserMs.HasValue ? runs.Sum(run => run.UserMs) : null,
            KernelMs = runs[0].KernelMs.HasValue ? runs.Sum(run => run.KernelMs) : null,
            WaitedPeakRssBytes = runs.Max(run => run.WaitedPeakRssBytes),
            MinorFaults = runs[0].MinorFaults.HasValue ? runs.Sum(run => run.MinorFaults) : null,
            MajorFaults = runs[0].MajorFaults.HasValue ? runs.Sum(run => run.MajorFaults) : null
        };
    }
}
