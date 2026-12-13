using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Profiling.Historical;

// The old one-off stress-harness protocol lives in this DagFlow extension,
// not in the workflow planner or the general profiler backend.
public static partial class DagFlowHistoricalCapture
{
    private static readonly string[] Scenarios =
    [
        "external-contention", "hot-shard-skew", "local-overflow",
        "nested-helping", "mixed-chaos", "idle-burst"
    ];

    private static readonly string[] Events =
    [
        "cycles:u", "instructions:u", "branches:u", "branch-misses:u",
        "cache-references:u", "cache-misses:u", "page-faults"
    ];

    private static readonly string[] Variants = ["o3", "o3-lto"];

    /// <summary>Executes historical capture through the existing journal-backed command dispatcher.</summary>
    /// <remarks>Cancellation stops this request-owned capture; it does not roll back commands or permit replay of unknown effects.</remarks>
    public static Task<int> RunAsync(DagFlowHistoricalOptions options, CancellationToken ct) =>
        RunCoreAsync(options, null, ct);

    /// <summary>Owns a single run lease, frozen input snapshot and persisted measurement order.</summary>
    /// <remarks>
    /// Native admission and durable schedule persistence precede the journaled permission probe and capture commands. Configure/build and capture diagnostics retain their existing
    /// prerequisites. Exceptions leave evidence for fail-closed journal recovery, not an assumed terminal success.
    /// </remarks>
    /// <param name="options">Capture inputs; the seed list is copied before asynchronous work.</param>
    /// <param name="expectedSourceIdentity">Batch snapshot hash to require, or null for the first/single experiment.</param>
    /// <param name="ct">Capture execution lifetime; journal safety commits remain owned by the dispatcher.</param>
    /// <param name="legacySeedChild">Retain the existing authoring protocol required by the multi-seed parent index.</param>
    /// <param name="fault">Optional observer at durable capture boundaries for interruption tests.</param>
    internal static async Task<int> RunCoreAsync(DagFlowHistoricalOptions options, string? expectedSourceIdentity,
        CancellationToken ct, bool legacySeedChild = false, Action<HistoricalCaptureBoundary>? fault = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options = options with { Seeds = HistoricalSchedule.Seeds(options) };
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Historical perf protocol requires Linux.");
        }

        HistoricalSchedule.Validate(options);
        if (HistoricalSchedule.Seeds(options).Length > 1)
        {
            return await HistoricalExperiments.RunAsync(options, ct);
        }

        string root = Path.GetFullPath(options.SourceDirectory);
        string output = CMake.Build.BuildTreeOwnership.CanonicalPath(options.OutputDirectory);
        string source = Path.Combine(output, "source");
        string manifestPath = Path.Combine(output, "manifest.json");
        _ = Directory.CreateDirectory(output);
        ArtifactStoreFiles.RequireUnredirected(Path.Combine(output, ".historical-capture.lock"));
        await using FileStream runLease = new(Path.Combine(output, ".historical-capture.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        bool hasNumerical = Path.Exists(Path.Combine(output, HistoricalNumericalStore.NamespaceName));
        bool nativeJournal = options.Resume && OrderedCommandJournal.Exists(output) &&
                             new OrderedCommandJournal(output, historicalAuthority: true).IsHistoricalWriter();
        bool nativeCapture = options.Resume
            ? nativeJournal || (hasNumerical && !File.Exists(manifestPath))
            : !legacySeedChild;
        if ((!options.Resume || !nativeCapture) && !File.Exists(Path.Combine(root, "bench/stress_harness.cpp")))
        {
            throw new ArgumentException("Source is not a DagFlow stress-harness tree.");
        }

        if (!options.Resume && (File.Exists(manifestPath) || Directory.Exists(source) || hasNumerical ||
                                OrderedCommandJournal.Exists(output) ||
                                File.Exists(Path.Combine(output, "historical-completion.json"))))
        {
            throw new IOException("Output already contains a measurement; choose a fresh directory or --resume.");
        }

        if (options.Resume && !nativeCapture && !File.Exists(manifestPath))
        {
            throw new InvalidDataException("Cannot resume without the original supported historical admission.");
        }

        string cpus = (await File.ReadAllLinesAsync("/proc/self/status", ct))
                      .FirstOrDefault(x => x.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal))?
                      .Split(':', 2)[1].Trim()
                      ?? throw new IOException("Host CPU allowance unavailable.");
        if (!nativeCapture)
        {
            await ProbePerfAsync(root, cpus, ct);
        }

        _ = Directory.CreateDirectory(Path.Combine(output, "logs"));
        if (!options.Resume)
        {
            _ = Directory.CreateDirectory(source);
            foreach (string? name in new[] { "include", "src", "cmake", "bench" })
            {
                CopyDirectory(Path.Combine(root, name), Path.Combine(source, name));
            }

            File.Copy(Path.Combine(root, "CMakeLists.txt"), Path.Combine(source, "CMakeLists.txt"));
        }

        Dictionary<string, string> environment = new(StringComparer.Ordinal)
        { ["LC_ALL"] = "C", ["DEBUGINFOD_URLS"] = "" };
        JsonObject? resumedManifest = options.Resume && !nativeCapture
            ? JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, ct))?.AsObject()
              ?? throw new InvalidDataException("Invalid historical manifest.")
            : null;
        int? journalVersion = resumedManifest?["native_command_journal_version"]?.GetValue<int>();
        if (journalVersion is not (null or 1) || (options.Resume && !nativeCapture && journalVersion is null &&
                                                  OrderedCommandJournal.Exists(output)))
        {
            throw new InvalidDataException("Unsupported or missing historical native command journal version.");
        }

        JsonArray commands = options.Resume && !nativeCapture
            ? await OrderedCommandJournal.LoadProjectionAsync(output, journalVersion == 1, ct, writable: true)
            : [];

        using HistoricalProgress progress = new(options.TimingTrials, options.StatTrials, options.Resume,
            includeProbe: nativeCapture);
        WorkflowCommandDispatcher? dispatcher =
            nativeCapture ? null : new(output, commands, options.Resume, environment, progress.Observe);
        WorkflowCommandDispatcher.Historical? nativeDispatcher = null;
        Dictionary<string, string> builtDigests = new(StringComparer.Ordinal);

        static string? DeclaredOutput(string executable, string[] argv)
        {
            // perf creates outputs independently of our captured stdout/stderr.
            int begin = 0;
            if (Path.GetFileName(executable) == "taskset")
            {
                int nested = Array.IndexOf(argv, "perf");
                if (nested < 0)
                {
                    return null;
                }

                begin = nested + 1;
            }
            else if (Path.GetFileName(executable) != "perf")
            {
                return null;
            }

            if (argv.Length <= begin || argv[begin] is not ("stat" or "record"))
            {
                return null;
            }

            int index = Array.IndexOf(argv, "-o", begin + 1);
            return index >= 0 && index + 1 < argv.Length ? argv[index + 1] : null;
        }

        async Task<string> Run(string label, string executable, IEnumerable<string> arguments, int timeoutSeconds = 300)
        {
            string[] argv = [.. arguments];
            string? declared = DeclaredOutput(executable, argv);
            if (nativeDispatcher is null)
            {
                return await dispatcher!.RunAsync(label, executable, argv, declared, timeoutSeconds, ct);
            }

            string? binary = executable == "cmake" && argv is ["--build", string build, ..]
                ? Path.Combine(build, "dagflow-stress-bench")
                : null;
            OrderedCommandJournal.Entry committed = await nativeDispatcher.RunAsync(label, executable, argv,
                binary ?? declared,
                timeoutSeconds, null, allowDispatch: true, ct);
            string stdout = await nativeDispatcher.ReadStdoutAsync(committed, ct);
            if (binary is not null)
            {
                builtDigests.Add(binary, committed.Outcome!.OutputSha256!);
            }

            return stdout;
        }

        Task<string> BinaryDigest(string path, CancellationToken token) => nativeCapture
            ? Task.FromResult(builtDigests[path])
            : CommandExecution.Sha256Async(path, token);

        JsonObject sourceHashes = [];
        foreach (string? file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                     .Order(StringComparer.Ordinal))
        {
            sourceHashes[Path.GetRelativePath(source, file).Replace('\\', '/')] =
                await CommandExecution.Sha256Async(file, ct);
        }

        if (!options.Resume)
        {
            foreach ((string? relative, JsonNode? hash) in sourceHashes)
            {
                if (await CommandExecution.Sha256Async(Path.Combine(root, relative), ct)
                    != hash!.GetValue<string>())
                {
                    throw new InvalidDataException("Source changed while snapshotting: " + relative);
                }
            }
        }

        JsonObject manifest = resumedManifest ?? new JsonObject
        {
            ["native_command_journal_version"] = nativeCapture ? 2 : 1,
            ["started_utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["source"] = "bench/stress_harness.cpp only; scenario selection; original workload counts",
            ["cpus"] = cpus,
            ["pin_threads"] = false,
            ["allocator"] = "mimalloc",
            ["timing_trials"] = options.TimingTrials,
            ["stat_trials"] = options.StatTrials,
            ["jobs"] = options.Jobs,
            ["events"] = new JsonArray([.. Events.Select(x => (JsonNode?)JsonValue.Create(x))]),
            ["record_event"] = "cycles:u",
            ["call_graph"] = "dwarf,16384",
            ["frequency_locked"] = false,
            ["build"] = "static DagFlow, dynamic mimalloc; O3 -g -DNDEBUG; lld for both",
            ["source_sha256"] = sourceHashes.DeepClone(),
            ["ordering"] = options.ShuffleAlgorithm == "python-legacy" &&
                           HistoricalSchedule.Seeds(options).Single() == 20260930 &&
                           options.ScheduleStrategy == "random-interleaved" && options.ShuffleScope == "block"
                ? "Python random.Random(20260930) shuffle schedule"
                : "Saved historical schedule/v1"
        };
        if (options.Resume && !nativeCapture)
        {
            if (manifest["source_sha256"]?.ToJsonString() != sourceHashes.ToJsonString()
                || manifest["cpus"]?.GetValue<string>() != cpus
                || manifest["timing_trials"]?.GetValue<int>() != options.TimingTrials
                || manifest["stat_trials"]?.GetValue<int>() != options.StatTrials
                || (manifest["jobs"] is not null && manifest["jobs"]!.GetValue<int>() != options.Jobs))
            {
                throw new InvalidDataException("Cannot resume changed source, affinity or trial counts.");
            }

            foreach (JsonNode? binary in manifest["binaries"]?.AsObject().Select(x => x.Value)
                                         ?? [])
            {
                if (await CommandExecution.Sha256Async(binary!["path"]!.GetValue<string>(), ct)
                    != binary["sha256"]!.GetValue<string>())
                {
                    throw new InvalidDataException("Cannot resume modified binary.");
                }
            }
        }

        string sourceIdentity = HistoricalSchedule.Hash(sourceHashes.ToJsonString());
        if (expectedSourceIdentity is not null && expectedSourceIdentity != sourceIdentity)
        {
            throw new InvalidDataException("Seed experiments require an identical frozen source/workload set.");
        }

        HistoricalNumericalStore? numerical = null;
        DocumentDescriptor? admissionDescriptor = null;
        HistoricalAdmissionEvidence? captureAdmission = null;
        OrderedCommandJournal? journal = nativeCapture
            ? (options.Resume ? null : new(output))
            : (manifest["native_command_journal_version"]?.GetValue<int>() == 1 ? new(output) : null);
        if (nativeCapture && !options.Resume)
        {
            journal!.Initialize();
        }

        OrderedCommandJournal.HistoricalScheduleReference? binding = journal?.FindHistoricalSchedule();
        HistoricalScheduleEvidence schedule;
        if (nativeCapture && options.Resume)
        {
            (HistoricalNumericalStore reopened, VerifiedHistoricalCompletion? terminal) =
                await HistoricalNumericalStore.ReadAuthorityAsync(output, null, ct);
            numerical = reopened;
            schedule = numerical.Schedule;
            (DocumentDescriptor retainedAdmission, HistoricalAdmissionEvidence evidence) =
                await numerical.ReadAdmissionAsync(ct)
                ?? throw new InvalidDataException(
                    "Native historical admission is missing. Preserve the run and use a fresh output directory.");
            admissionDescriptor = retainedAdmission;
            captureAdmission = evidence;
            manifest["started_utc"] = Instant(evidence.StartedUtcTicks);
            HistoricalAdmissionEvidence requested = Admission(numerical, manifest, sourceHashes, sourceIdentity);
            if (!requested.Encode().AsSpan().SequenceEqual(evidence.Encode()))
            {
                throw new InvalidDataException("Cannot resume changed historical admission or source snapshot.");
            }

            HistoricalSchedule.VerifyNative(schedule, options, sourceIdentity, cpus, []);
            if (terminal is not null)
            {
                return await DagFlowHistoricalReport.RenderVerifiedAsync(output, numerical, terminal, ct);
            }
        }
        else if (binding is not null)
        {
            schedule = await HistoricalScheduleDocuments.ReadAsync(output, binding, null, ct);
            if (manifest["schedule_sha256"]?.GetValue<string>() != schedule.PublicSha256)
            {
                throw new InvalidDataException("Historical manifest differs from the verified schedule.");
            }
        }
        else if (options.Resume)
        {
            if (manifest["native_schedule_version"] is not null)
            {
                throw new InvalidDataException(
                    "Historical ordered command journal lacks its typed schedule reference.");
            }

            JsonObject saved = await HistoricalSchedule.LoadAsync(options, sourceIdentity, manifest, commands, ct);
            string digest = manifest["schedule_sha256"]!.GetValue<string>();
            journal?.VerifySchedule(digest);
            schedule = HistoricalSchedule.ToNative(saved, options, sourceIdentity, cpus, digest);
        }
        else
        {
            JsonObject projection = HistoricalSchedule.Create(options, sourceIdentity);
            projection["schemaVersion"] = 2;
            string digest = HistoricalSchedule.Hash(projection.ToJsonString() + "\n");
            schedule = HistoricalSchedule.ToNative(projection, options, sourceIdentity, cpus, digest);
            binding = await HistoricalScheduleDocuments.PublishAsync(output, schedule, ct);
            journal!.BindHistoricalSchedule(binding, previous: null);
            if (!nativeCapture)
            {
                await HistoricalSchedule.SaveAsync(Path.Combine(output, "schedule.json"), projection, ct);
            }

            manifest["schedule_sha256"] = digest;
        }

        HistoricalSchedule.VerifyNative(schedule, options, sourceIdentity, cpus, commands);
        if (binding is not null)
        {
            manifest["native_schedule_version"] = 1;
        }

        manifest["schedule_file"] = "schedule.json";
        manifest["scheduling"] = HistoricalSchedule.ProjectScheduling(schedule, options);

        Task SaveManifest() => nativeCapture
            ? Task.CompletedTask
            : DurableByteWriter.WriteAsync(manifestPath,
                Encoding.UTF8.GetBytes(manifest.ToJsonString() + "\n"), ct);

        if (nativeCapture)
        {
            numerical ??= await HistoricalNumericalStore.OpenAuthorityAsync(output, true, ct);
            captureAdmission ??= Admission(numerical, manifest, sourceHashes, sourceIdentity);
            admissionDescriptor ??= await numerical.PublishAdmissionAsync(captureAdmission, ct);
            nativeDispatcher = new(output, environment, item =>
            {
                progress.Observe(item);
                if (item.Type == "started" && (item.Label.StartsWith("time-", StringComparison.Ordinal) ||
                                               item.Label.StartsWith("stat-", StringComparison.Ordinal)))
                {
                    fault?.Invoke(HistoricalCaptureBoundary.MeasurementIntentCommitted);
                }
            });
            if (options.Resume)
            {
                await VerifyPublishedPrefixAsync(numerical, nativeDispatcher, ct);
            }

            _ = await Run("perf-probe", "perf", [
                "record", "-o", Path.Combine(output, "logs", "perf-probe.data"),
                "-e", "cycles:u", "-c", "10000", "--call-graph", "dwarf,16384", "--", "taskset", "-c", cpus, "true"
            ], 10);
        }
        else
        {
            await SaveManifest();
        }

        string cpuEvidence = await Run("cpu", "lscpu", []);
        string compilerEvidence = await Run("compiler", "clang++", ["--version"]);
        string perfEvidence = await Run("perf-version", "perf", ["version", "--build-options"]);
        if (!options.Resume || nativeCapture)
        {
            manifest["cpu"] = cpuEvidence;
            manifest["compiler"] = compilerEvidence;
            manifest["perf"] = perfEvidence;
        }

        await SaveManifest();
        Dictionary<string, string> binaries = new(StringComparer.Ordinal);
        foreach (string profile in Variants)
        {
            string build = Path.Combine(output, "build", profile);
            _ = await Run(profile + "-configure", "cmake", [
                "-S", source, "-B", build, "-G", "Ninja",
                "-DCMAKE_CXX_COMPILER=clang++", "-DCMAKE_BUILD_TYPE=Release",
                "-DCMAKE_CXX_FLAGS_RELEASE=-O3 -g -DNDEBUG",
                "-DDAGFLOW_BUILD_SHARED=OFF", "-DDAGFLOW_BUILD_STATIC=ON", "-DDAGFLOW_INSTALL=OFF",
                "-DDAGFLOW_BUILD_EXAMPLES=OFF", "-DDAGFLOW_BUILD_STRESS_BENCH=ON",
                "-DDAGFLOW_BUILD_TESTS=OFF", "-DDAGFLOW_USE_LLD=ON",
                "-DDAGFLOW_ENABLE_NATIVE=OFF", "-DDAGFLOW_PGO_MODE=none",
                "-DDAGFLOW_ALLOCATOR=mimalloc", "-DDAGFLOW_LTO_MODE=" + (profile == "o3" ? "none" : "full")
            ]);
            _ = await Run(profile + "-build", "cmake",
            [
                "--build", build, "--target", "dagflow_stress_bench", "-j",
                options.Jobs.ToString(CultureInfo.InvariantCulture)
            ]);
            string binary = Path.Combine(build, "dagflow-stress-bench");
            if (!File.Exists(binary))
            {
                throw new FileNotFoundException("Stress benchmark missing.", binary);
            }

            binaries[profile] = binary;
            _ = await Run(profile + "-ldd", "ldd", [binary]);
        }

        manifest["binaries"] = new JsonObject();
        foreach ((string? profile, string? binary) in binaries)
        {
            manifest["binaries"]![profile] = new JsonObject
            {
                ["path"] = binary,
                ["sha256"] = await BinaryDigest(binary, ct)
            };
        }

        await SaveManifest();
        List<JsonObject> timings = [];
        List<JsonObject> counters = [];

        string[] Invocation(string profile, int workers, string scenario) =>
        [
            "-c", cpus, binaries[profile], "--workers", workers.ToString(CultureInfo.InvariantCulture),
            "--scenario", scenario
        ];

        if (numerical is not null)
        {
            await PublishMeasurementsAsync(numerical, nativeDispatcher!, output, Invocation,
                manifest["binaries"]!.AsObject(), fault, ct);
            (timings, counters) = await ReadMeasurementsAsync(numerical, ct);
        }
        else
        {
            for (int ordinal = 0; ordinal < schedule.Entries.Count; ordinal++)
            {
                ct.ThrowIfCancellationRequested();
                HistoricalScheduleItem entry = schedule.Entries[ordinal];
                string kind = entry.Kind;
                string profile = entry.Profile;
                int workers = entry.Workers;
                string scenario = entry.Scenario;
                string label = entry.Label;
                JsonObject row;
                if (kind == "time")
                {
                    string stdout = await Run(label, "taskset", Invocation(profile, workers, scenario),
                        schedule.TimeoutSeconds);
                    row = ParseTiming(stdout, scenario);
                }
                else
                {
                    string csv = Path.Combine(output, label + ".csv");
                    _ = await Run(label, "perf", new[]
                    {
                        "stat", "-x", ";", "-o", csv, "-e", string.Join(",", Events), "--", "taskset"
                    }.Concat(Invocation(profile, workers, scenario)), schedule.TimeoutSeconds);
                    (JsonObject counts, JsonObject running) = ParseStat(await File.ReadAllTextAsync(csv, ct));
                    row = new JsonObject { ["counts"] = counts, ["running_pct"] = running };
                }

                HistoricalNumericalProjection.AddPlacement(row, schedule, ordinal);
                if (kind == "time")
                {
                    timings.Add(row);
                    await WriteLines(Path.Combine(output, "timings.jsonl"), timings, ct);
                }
                else
                {
                    counters.Add(row);
                    await WriteLines(Path.Combine(output, "counters.jsonl"), counters, ct);
                }
            }
        }

        manifest["sampling"] = "fixed period max(10000, median stat cycles / 1500); weighted by period";
        manifest["profile_periods"] = new JsonObject();
        List<HistoricalSamplingPeriod> periods = [];
        foreach (string profile in Variants)
        {
            foreach (int workers in new[] { 1, 4 })
            {
                foreach (string scenario in Scenarios)
                {
                    string label = profile + "-" + workers + "-" + scenario;
                    string directory = Path.Combine(output, "profiles", label);
                    _ = Directory.CreateDirectory(directory);
                    IEnumerable<double> cycles = counters.Where(row => RowIs(row, profile, workers, scenario))
                        .Select(row => row["counts"]!["cycles:u"]!.GetValue<double>());
                    int period = Math.Max(10000, (int)(Median(cycles) / 1500));
                    manifest["profile_periods"]![label] = period;
                    periods.Add(new(label, false, (uint)period));
                    string data = Path.Combine(directory, "perf.data");
                    _ = await Run("periodic-record-" + label, "perf",
                        new[]
                        {
                            "record", "-o", data, "-e", "cycles:u", "-c",
                            period.ToString(CultureInfo.InvariantCulture), "--call-graph", "dwarf,16384",
                            "--", "taskset"
                        }.Concat(Invocation(profile, workers, scenario)));
                    string flat = await Run("periodic-flat-" + label, "perf",
                    [
                        "report", "-i", data, "--stdio", "--no-children", "--sort", "symbol,dso",
                        "--percent-limit", "0.5"
                    ]);
                    await File.WriteAllTextAsync(Path.Combine(directory, "hotspots.txt"), flat, ct);
                    string graph = await Run("periodic-callgraph-" + label, "perf",
                    [
                        "report", "-i", data, "--stdio", "--children", "--call-graph",
                        "graph,0.5,caller", "--percent-limit", "0.5"
                    ]);
                    await File.WriteAllTextAsync(Path.Combine(directory, "callgraph.txt"), graph, ct);
                    string script = await Run("periodic-flame-" + label, "perf",
                        ["script", "-i", data, "-F", "comm,pid,tid,time,period,event,ip,sym,dso"]);
                    await SaveFlamegraphAsync(script, Path.Combine(directory, "flamegraph.json"), ct);
                }
            }
        }

        await SaveManifest();
        JsonArray summary = Summarize(timings, counters);
        await CaptureFramePointers(output, source, cpus, summary, manifest, Run, SaveManifest, BinaryDigest, periods,
            ct);
        if (numerical is not null)
        {
            nativeDispatcher!.RequireEnd();
            DocumentDescriptor sealedMeasurements = await numerical.SealAsync(ct);
            fault?.Invoke(HistoricalCaptureBoundary.MeasurementsSealed);
            HistoricalResultEvidence evidence =
                CaptureResult(output, manifest, periods, admissionDescriptor!, sealedMeasurements);
            _ = await numerical.PublishResultAsync(evidence, ct);
            long finish = DateTimeOffset.UtcNow.UtcTicks;
            _ = await numerical.PublishCompletionAsync(finish, ct);
            progress.Phase("Rendering historical SVG/HTML report");
            int exported = await DagFlowHistoricalReport.RenderAsync(output, ct);
            progress.Phase("Historical capture complete");
            return exported;
        }

        await File.WriteAllTextAsync(Path.Combine(output, "summary.json"), summary.ToJsonString() + "\n", ct);
        await WriteCsv(Path.Combine(output, "summary.csv"), summary, ct);
        progress.Phase("Rendering historical SVG/HTML report");
        int result = await DagFlowHistoricalReport.RenderAsync(output, ct);
        if (result == 0)
        {
            manifest["finished_utc"] ??= DateTimeOffset.UtcNow.ToString("O");
            await SaveManifest();
            JsonObject hashes = [];
            string[] outputs = binding is null
                ? ["manifest.json", "schedule.json", "timings.jsonl", "counters.jsonl", "summary.json"]
                : ["manifest.json", "timings.jsonl", "counters.jsonl", "summary.json"];
            foreach (string name in outputs)
            {
                hashes[name] = await CommandExecution.Sha256Async(Path.Combine(output, name), ct);
            }

            JsonObject completion = new() { ["schemaVersion"] = 1, ["status"] = "succeeded", ["sha256"] = hashes };
            if (manifest["native_command_journal_version"]?.GetValue<int>() == 1)
            {
                OrderedCommandJournal native = new(output);
                JsonArray committed = native.ReadProjection();
                if (committed.Count == 0 || committed.Any(x =>
                        x?["returncode"]?.GetValue<int>() != 0 || x?["timed_out"]?.GetValue<bool>() != false))
                {
                    throw new InvalidDataException("Historical capture has unresolved native command evidence.");
                }

                completion["schemaVersion"] = binding is null ? 2 : 3;
                if (binding is not null)
                {
                    completion["schedule_native_sha256"] = binding.Blob;
                }

                completion["commands_native_sha256"] = OrderedCommandJournal.Hash(committed.ToJsonString());
                await native.WriteProjectionAsync(committed);
            }

            await HistoricalSchedule.SaveAsync(Path.Combine(output, "historical-completion.json"), completion, ct);
        }

        progress.Phase("Historical capture complete");
        return result;
    }

    private static async Task ProbePerfAsync(string root, string cpus, CancellationToken ct)
    {
        string probe = Path.Combine(Path.GetTempPath(), "cmw-perf-probe-" + Guid.NewGuid().ToString("N") + ".data");
        try
        {
            CommandResult permission = await CommandExecution.RunAsync("perf",
                [
                    "record", "-o", probe, "-e", "cycles:u", "-c", "10000",
                    "--call-graph", "dwarf,16384", "--",
                    "taskset", "-c", cpus, "true"
                ], root,
                TimeSpan.FromSeconds(10), new Dictionary<string, string?> { ["LC_ALL"] = "C" }, ct);
            if (permission.TimedOut || permission.ExitCode != 0 || !File.Exists(probe))
            {
                throw new InvalidOperationException("Historical perf recording unavailable: "
                                                    + permission.Output[^Math.Min(1500, permission.Output.Length)..]);
            }
        }
        finally
        {
            if (File.Exists(probe))
            {
                File.Delete(probe);
            }
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        _ = Directory.CreateDirectory(to);
        foreach (string directory in Directory.EnumerateDirectories(from))
        {
            CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
        }

        foreach (string file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }
    }

    private static async Task WriteLines(string path, IEnumerable<JsonObject> rows, CancellationToken ct) =>
        await File.WriteAllTextAsync(path, string.Join("\n", rows.Select(x => x.ToJsonString())) + "\n", ct);

    private static bool RowIs(JsonObject row, string profile, int workers, string scenario) =>
        row["profile"]!.GetValue<string>() == profile
        && row["workers"]!.GetValue<int>() == workers
        && row["scenario"]!.GetValue<string>() == scenario;

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length == 0
            ? throw new InvalidDataException("Missing measurement rows.")
            : sorted.Length % 2 == 1
                ? sorted[sorted.Length / 2]
                : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }

    /// <summary>Converts a scenario timing line into the archived experiment units.</summary>
    /// <remarks>
    /// idle-burst reports p50/p99/max directly in microseconds. Other scenarios convert median/min/max from
    /// milliseconds to microseconds and preserve throughput as million tasks per second. Missing scenario
    /// lines, required fields or malformed numbers fail rather than substituting timing samples.
    /// </remarks>
    internal static JsonObject ParseTiming(string stdout, string scenario) =>
        HistoricalNumericalProjection.TimingRow(HistoricalNumericalProjection.ParseTiming(stdout, scenario));

    /// <summary>Parses perf-stat event counts and optional running percentages.</summary>
    internal static (JsonObject Counts, JsonObject Running) ParseStat(string text) =>
        HistoricalNumericalProjection.CounterFields(HistoricalNumericalProjection.ParseCounters(text));

    internal static JsonArray Summarize(IReadOnlyList<JsonObject> timings, IReadOnlyList<JsonObject> counters)
    {
        JsonArray result = [];
        foreach (string profile in Variants)
        {
            foreach (int workers in new[] { 1, 4 })
            {
                foreach (string scenario in Scenarios)
                {
                    JsonObject[] selected = [.. timings.Where(row => RowIs(row, profile, workers, scenario))];
                    JsonObject[] stats = [.. counters.Where(row => RowIs(row, profile, workers, scenario))];
                    double[] time = [.. selected.Select(row => row["time_us"]!.GetValue<double>())];
                    JsonObject row = new()
                    {
                        ["profile"] = profile,
                        ["workers"] = workers,
                        ["scenario"] = scenario,
                        ["time_us"] = Median(time),
                        ["min_trial_us"] = time.Min(),
                        ["max_trial_us"] = time.Max()
                    };
                    if (scenario == "idle-burst")
                    {
                        row["p99_us"] = Median(selected.Select(x => x["p99_us"]!.GetValue<double>()));
                    }

                    foreach (string eventName in Events)
                    {
                        row[eventName] = Median(stats.Select(x => x["counts"]![eventName]!.GetValue<double>()));
                    }

                    row["ipc"] = Median(stats.Select(x => x["counts"]!["instructions:u"]!.GetValue<double>()
                                                          / x["counts"]!["cycles:u"]!.GetValue<double>()));
                    row["branch_miss_pct"] = Median(stats.Select(x => 100 *
                                                                      x["counts"]!["branch-misses:u"]!
                                                                          .GetValue<double>()
                                                                      / x["counts"]!["branches:u"]!
                                                                          .GetValue<double>()));
                    row["cache_miss_pct"] = Median(stats.Select(x => 100 *
                                                                     x["counts"]!["cache-misses:u"]!.GetValue<double>()
                                                                     / x["counts"]!["cache-references:u"]!
                                                                         .GetValue<double>()));
                    row["min_counter_running_pct"] = stats.SelectMany(x => x["running_pct"]!.AsObject())
                        .Select(x => x.Value!.GetValue<double>()).DefaultIfEmpty(0).Min();
                    if (profile == "o3-lto")
                    {
                        Dictionary<int, double> before = timings.Where(x => RowIs(x, "o3", workers, scenario))
                            .ToDictionary(x => x["trial"]!.GetValue<int>(), x => x["time_us"]!.GetValue<double>());
                        double[] changes =
                        [
                            .. selected.Select(x => 100 *
                                                    ((x["time_us"]!.GetValue<double>() /
                                                      before[x["trial"]!.GetValue<int>()]) - 1))
                        ];
                        row["paired_time_change_pct"] = Median(changes);
                        row["min_paired_change_pct"] = changes.Min();
                        row["max_paired_change_pct"] = changes.Max();
                    }

                    result.Add((JsonNode?)row);
                }
            }
        }

        return result;
    }

    private static async Task WriteCsv(string path, JsonArray rows, CancellationToken ct)
    {
        string[] columns =
            [.. rows.SelectMany(x => x!.AsObject().Select(pair => pair.Key)).Distinct(StringComparer.Ordinal)];
        static string Escape(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        StringBuilder csv = new(string.Join(",", columns.Select(Escape)) + "\n");
        foreach (JsonNode? row in rows)
        {
            _ = csv.Append(string.Join(",", columns.Select(key =>
                Escape(row![key]?.ToString() ?? "")))).Append('\n');
        }

        await File.WriteAllTextAsync(path, csv.ToString(), ct);
    }

    private static async Task SaveFlamegraphAsync(string stdout, string path, CancellationToken ct)
    {
        JsonObject tree = DagFlowHistoricalFlamegraph.Parse(new StringReader(stdout), ct);
        string json = tree.ToJsonString() + "\n";
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporary, json, ct);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static async Task CaptureFramePointers(string output, string source,
        string cpus, JsonArray summary,
        JsonObject manifest, Func<string, string, IEnumerable<string>, int, Task<string>> run,
        Func<Task> saveManifest, Func<string, CancellationToken, Task<string>> binaryDigest,
        List<HistoricalSamplingPeriod> periods, CancellationToken ct)
    {
        JsonObject fpBinaries = [];
        foreach (string profile in Variants)
        {
            string build = Path.Combine(output, "build", profile + "-fp");
            _ = await run("fp-configure-" + profile, "cmake", [
                "-S", source, "-B", build, "-G", "Ninja",
                "-DCMAKE_CXX_COMPILER=clang++", "-DCMAKE_BUILD_TYPE=Release",
                "-DCMAKE_CXX_FLAGS_RELEASE=-O3 -g -DNDEBUG -fno-omit-frame-pointer -mno-omit-leaf-frame-pointer",
                "-DDAGFLOW_BUILD_SHARED=OFF", "-DDAGFLOW_BUILD_STATIC=ON", "-DDAGFLOW_INSTALL=OFF",
                "-DDAGFLOW_BUILD_EXAMPLES=OFF", "-DDAGFLOW_BUILD_STRESS_BENCH=ON",
                "-DDAGFLOW_BUILD_TESTS=OFF", "-DDAGFLOW_USE_LLD=ON",
                "-DDAGFLOW_ENABLE_NATIVE=OFF", "-DDAGFLOW_PGO_MODE=none",
                "-DDAGFLOW_ALLOCATOR=mimalloc", "-DDAGFLOW_LTO_MODE=" + (profile == "o3" ? "none" : "full")
            ], 300);
            _ = await run("fp-build-" + profile, "cmake",
                ["--build", build, "--target", "dagflow_stress_bench", "-j", "4"], 300);
            string binary = Path.Combine(build, "dagflow-stress-bench");
            fpBinaries[profile] = new JsonObject
            {
                ["path"] = binary,
                ["sha256"] = await binaryDigest(binary, ct)
            };
        }

        foreach (string profile in Variants)
        {
            foreach (int workers in new[] { 1, 4 })
            {
                foreach (string scenario in Scenarios)
                {
                    string label = profile + "-" + workers + "-" + scenario;
                    JsonObject row = summary.Select(x => x!.AsObject())
                        .Single(x => RowIs(x, profile, workers, scenario));
                    int period = Math.Max(10000, (int)(row["cycles:u"]!.GetValue<double>() / 1500));
                    periods.Add(new(label, true, (uint)period));
                    string directory = Path.Combine(output, "profiles-fp", label);
                    _ = Directory.CreateDirectory(directory);
                    string data = Path.Combine(directory, "perf.data");
                    string binary = fpBinaries[profile]!["path"]!.GetValue<string>();
                    _ = await run("fp-record-" + label, "taskset",
                    [
                        "-c", cpus, "perf", "record", "-o", data, "-e", "cycles:u", "-c",
                        period.ToString(CultureInfo.InvariantCulture),
                        "--call-graph", "fp", "--", binary, "--workers",
                        workers.ToString(CultureInfo.InvariantCulture), "--scenario", scenario
                    ], 300);
                    string flat = await run("fp-hotspots-" + label, "perf",
                    [
                        "report", "-i", data, "--stdio", "--percent-limit", "0.5",
                        "--no-children", "--sort", "symbol,dso"
                    ], 300);
                    await File.WriteAllTextAsync(Path.Combine(directory, "hotspots.txt"), flat, ct);
                    string graph = await run("fp-callgraph-" + label, "perf",
                    [
                        "report", "-i", data, "--stdio", "--percent-limit", "0.5",
                        "--children", "--call-graph", "graph,0.5,caller"
                    ], 300);
                    await File.WriteAllTextAsync(Path.Combine(directory, "callgraph.txt"), graph, ct);
                    string script = await run("fp-flame-" + label, "perf",
                        ["script", "-i", data, "-F", "comm,pid,tid,time,period,event,ip,sym,dso"], 300);
                    await SaveFlamegraphAsync(script, Path.Combine(directory, "flamegraph.json"), ct);
                }
            }
        }

        manifest["diagnostic_frame_pointers"] = new JsonObject
        {
            ["flags"] = "-fno-omit-frame-pointer -mno-omit-leaf-frame-pointer",
            ["call_graph"] = "fp",
            ["cpus"] = cpus,
            ["purpose"] = "supplemental stacks only; excluded from primary timing/counter tables",
            ["binaries"] = fpBinaries
        };
        await saveManifest();
    }
}