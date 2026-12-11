using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Profiling.Backends;
using CMakeWorkflow.Profiling.Capture;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Performance;

internal sealed record MeasurementRow(string Kind, string Metric, string Identity, Workload Workload, int Edges,
    int Iteration, double Milliseconds, long? Units, object? Detail)
{
    public double? UnitsPerSecond => Milliseconds > 0 ? Units * 1000.0 / Milliseconds : null;
}

internal static class OptionDirectory
{
    internal static DirectoryInfo CreateScratch(string? parent)
    {
        if (parent is null)
        {
            return Directory.CreateTempSubdirectory("cmwf-p5-");
        }

        string path = Path.Combine(parent, "cmwf-" + Guid.NewGuid().ToString("N")[..12]);
        return OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal static void Create(string output)
    {
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        {
            throw new IOException("The output directory must be new or empty: " + output);
        }

        _ = Directory.CreateDirectory(output);
        using FileStream reservation = new(Path.Combine(output, ".campaign"), FileMode.CreateNew);
    }
}

internal static class Campaign
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<Topology>() }
    };

    internal static async Task RunAsync(Options options, CancellationTokenSource deadline)
    {
        CancellationToken ct = deadline.Token;
        (string Kind, SyntheticDag Dag)[] cases =
            [.. options.Cases().Select(entry => (entry.Kind, SyntheticDag.Generate(entry.Spec)))];
        OptionDirectory.Create(options.Output);
        if (options.ScratchRoot is not null)
        {
            _ = Directory.CreateDirectory(options.ScratchRoot);
        }
        object provenance = await Measurement.ProvenanceAsync(options, ct);
        await WriteJsonAsync(Path.Combine(options.Output, "provenance.json"), provenance, ct);
        List<MeasurementRow> results = [];
        foreach ((string kind, SyntheticDag dag) in cases)
        {
            Console.WriteLine($"{kind} {dag.Spec.Topology} nodes={dag.Spec.Nodes} edges={dag.EdgeCount} jobs={dag.Spec.Jobs}");
            for (int iteration = -options.Warmup; iteration < options.Iterations; iteration++)
            {
                ct.ThrowIfCancellationRequested();
                List<MeasurementRow> observed = [];
                DirectoryInfo root = OptionDirectory.CreateScratch(options.ScratchRoot);
                try
                {
                    switch (kind)
                    {
                        case "engine":
                            WorkflowDocument doc = dag.Document(root.FullName);
                            Engine engine = new(dag);
                            long timer = Stopwatch.GetTimestamp();
                            int planned = Engine.Plan(dag, doc);
                            Add("plan", timer, planned);
                            await RunEngineAsync(engine, null);
                            break;
                        case "process":
                            await RunEngineAsync(new(dag), options.Worker);
                            break;
                        case "host":
                            timer = Stopwatch.GetTimestamp();
                            object host = await HostCampaign.RunAsync(dag, options, root.FullName, deadline);
                            Add("lifecycle", timer, dag.Spec.Nodes, host);
                            break;
                        case "ssh":
                            timer = Stopwatch.GetTimestamp();
                            object remote = await SshCampaign.RunAsync(dag, options, ct);
                            Add("remote_lifecycle", timer, dag.Spec.Nodes, remote);
                            break;
                        case "storage":
                            using (Process self = Process.GetCurrentProcess())
                            {
                                ResourceSample before = ResourceSample.Read(self);
                                long storageStart = Stopwatch.GetTimestamp();
                                await MeasureStorageAsync(dag, root.FullName, options.Cache, Add, ct);
                                double elapsed = Measurement.ElapsedMs(storageStart);
                                ResourceSample after = ResourceSample.Read(self);
                                observed.Add(new(kind, "storage_campaign", dag.Identity, dag.Spec, dag.EdgeCount,
                                    iteration, elapsed, null, new
                                    {
                                        before,
                                        after,
                                        processWriteSyscallBytes = after.WriteSyscallBytes - before.WriteSyscallBytes,
                                        processReadSyscallBytes = after.ReadSyscallBytes - before.ReadSyscallBytes,
                                        observedProcessWriteBytes = after.StorageWriteBytes - before.StorageWriteBytes,
                                        observedProcessReadBytes = after.StorageReadBytes - before.StorageReadBytes,
                                        retainedFileBytes = Directory.EnumerateFiles(root.FullName, "*", SearchOption.AllDirectories)
                                            .Sum(file => new FileInfo(file).Length)
                                    }));
                            }
                            break;
                        default: throw new InvalidOperationException("Unknown campaign class.");
                    }
                }
                finally
                {
                    SqliteConnection.ClearAllPools();
                    root.Delete(recursive: true);
                }

                ct.ThrowIfCancellationRequested();
                if (iteration >= 0)
                {
                    Validate(observed);
                    results.AddRange(observed);
                    await WriteJsonAsync(Path.Combine(options.Output, "partial.json"), results, ct);
                }

                void Add(string metric, long start, long? units, object? detail = null) =>
                    observed.Add(new(kind, metric, dag.Identity, dag.Spec, dag.EdgeCount, iteration,
                        Measurement.ElapsedMs(start), units, detail));

                async Task RunEngineAsync(Engine engine, string? worker)
                {
                    using Process self = Process.GetCurrentProcess();
                    ResourceSample initial = ResourceSample.Read(self);
                    ManagedSample before = ManagedSample.Read();
                    long start = Stopwatch.GetTimestamp();
                    EngineResult count = await engine.RunAsync(worker, root.FullName, ct);
                    double elapsed = Measurement.ElapsedMs(start);
                    ManagedSample after = ManagedSample.Read();
                    observed.Add(new(kind, worker is null ? "scheduler" : "scheduler_with_processes",
                        dag.Identity, dag.Spec, dag.EdgeCount, iteration, elapsed, count.Succeeded + count.Failed, new
                        {
                            count,
                            runnerBefore = initial,
                            runnerAfter = ResourceSample.Read(self),
                            managedBefore = before,
                            managedAfter = after
                        }));
                }
            }
        }

        Validate(results);
        await WriteSummaryAsync(options.Output, results, ct);
        await WriteJsonAsync(Path.Combine(options.Output, "results.json"), new { provenance, results }, ct);
        File.Delete(Path.Combine(options.Output, "partial.json"));
        Console.WriteLine(options.Output);
    }

    private static async Task MeasureStorageAsync(SyntheticDag graph, string root, string cache,
        Action<string, long, long?, object?> add, CancellationToken ct)
    {
        WorkflowDocument document = graph.Document(root);
        long start = Stopwatch.GetTimestamp();
        byte[] staged = ProductionWorkflowCodec.Encode(document);
        add("encode", start, graph.Spec.Nodes, staged.Length);
        start = Stopwatch.GetTimestamp();
        byte[] canonical = CapnpWire.Canonicalize(staged);
        add("canonicalize", start, canonical.Length, null);
        start = Stopwatch.GetTimestamp();
        string hash = CapnpWire.HashCanonical(canonical);
        add("hash", start, canonical.Length, hash);
        start = Stopwatch.GetTimestamp();
        WorkflowDocument decoded = ProductionWorkflowCodec.Decode(canonical);
        add("decode", start, decoded.Nodes.Count, null);
        if (decoded.Nodes.Count != graph.Spec.Nodes)
        {
            throw new InvalidDataException("Decoded node count mismatch.");
        }

        start = Stopwatch.GetTimestamp();
        DocumentStore store = await DocumentStore.OpenProductionStoreAsync(Path.Combine(root, "documents"), ct);
        add("initialize_store", start, 1, null);
        if (cache == "warm")
        {
            _ = await store.PublishAsync(document, ct);
        }

        start = Stopwatch.GetTimestamp();
        DocumentDescriptor entry = await store.PublishAsync(document, ct);
        add("publish_document", start, 1, new { entry.Blob, entry.Id, canonicalBytes = canonical.Length });
        start = Stopwatch.GetTimestamp();
        DocumentDescriptor duplicate = await store.PublishAsync(document, ct);
        add("deduplicate_document", start, 1, null);
        if (duplicate.Id != entry.Id)
        {
            throw new InvalidDataException("Duplicate document identity changed.");
        }

        start = Stopwatch.GetTimestamp();
        using (DocumentSession session = await store.OpenAsync(entry.Id, ct: ct))
        {
            add("verified_open", start, 1, null);
            start = Stopwatch.GetTimestamp();
            int length = session.InspectWire(StorageBenchmarks.MiddleIdLength);
            add("partial_access", start, 1, length);
            if (length == 0)
            {
                throw new InvalidDataException("Empty document ID.");
            }
        }

        byte[] artifact = CapnpWire.Frame(canonical);
        string source = Path.Combine(root, "cas-input.capnp");
        string restored = Path.Combine(root, "cas-restored.capnp");
        await File.WriteAllBytesAsync(source, artifact, ct);
        string digest = Convert.ToHexStringLower(SHA256.HashData(artifact));
        CasActions actions = new(new ArtifactStoreFiles(Path.Combine(root, "artifact-cache")));
        start = Stopwatch.GetTimestamp();
        bool missed = await actions.TryRestoreAsync(digest, restored, ct);
        add("action_cache_cold_miss", start, 1, null);
        if (missed)
        {
            throw new InvalidDataException("The fresh Action Cache returned a hit.");
        }

        start = Stopwatch.GetTimestamp();
        await actions.PublishAsync(digest, source, digest, ct);
        add("cas_insert", start, artifact.Length, null);
        start = Stopwatch.GetTimestamp();
        await actions.PublishAsync(digest, source, digest, ct);
        add("cas_deduplicate", start, artifact.Length, null);
        start = Stopwatch.GetTimestamp();
        bool hit = await actions.TryRestoreAsync(digest, restored, ct);
        add("action_cache_hit_and_cas_restore", start, artifact.Length, null);
        if (!hit || Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(restored, ct))) != digest)
        {
            throw new InvalidDataException("Restored artifact differs from its digest.");
        }

        start = Stopwatch.GetTimestamp();
        await actions.DropAsync(digest, ct);
        add("action_cache_invalidate", start, 1, null);
        if (await actions.TryRestoreAsync(digest, restored, ct))
        {
            throw new InvalidDataException("Invalidated Action Cache entry was still returned.");
        }

        start = Stopwatch.GetTimestamp();
        DocumentId[] observed = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Task.Run(async () =>
        {
            if (index % 2 == 0)
            {
                using DocumentSession reader = await store.OpenAsync(entry.Id, ct: ct);
                return reader.Descriptor.Id;
            }

            return (await store.PublishAsync(document, ct)).Id;
        }, ct)));
        add("two_document_readers_two_duplicate_writers", start, 4, null);
        if (observed.Any(id => id != entry.Id))
        {
            throw new InvalidDataException("Concurrent document operations did not resolve the same identity.");
        }

        using SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "commit.sqlite"),
            Pooling = false
        }.ToString());
        start = Stopwatch.GetTimestamp();
        await connection.OpenAsync(ct);
        add("sqlite_connection_first", start, 1, null);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; CREATE TABLE measurements(value INTEGER); INSERT INTO measurements VALUES(0);";
        _ = await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "PRAGMA journal_mode";
        string? journalMode = (string?)await command.ExecuteScalarAsync(ct);
        command.CommandText = "PRAGMA synchronous";
        long synchronous = (long)(await command.ExecuteScalarAsync(ct) ?? -1L);
        if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase) || synchronous != 2)
        {
            throw new InvalidDataException("SQLite storage campaign requires actual WAL and FULL durability.");
        }

        for (int i = 0; i < 10; i++)
        {
            using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            command.Transaction = transaction;
            command.CommandText = "UPDATE measurements SET value = value + 1;";
            if (await command.ExecuteNonQueryAsync(ct) != 1)
            {
                throw new InvalidDataException("SQLite update count mismatch.");
            }

            start = Stopwatch.GetTimestamp();
            await transaction.CommitAsync(ct);
            add("sqlite_commit", start, 1, new { iteration = i, journalMode, synchronous });
        }
    }

    internal static async Task ProfileAsync(Options options, string[] args, CancellationToken ct)
    {
        OptionDirectory.Create(options.Output);
        ProfileProcess process = new();
        IProfilerBackend backend = OperatingSystem.IsLinux() ? new LinuxPerfBackend(process) :
            OperatingSystem.IsWindows() ? new WindowsEtwBackend(process) :
            OperatingSystem.IsMacOS() ? new MacInstrumentsBackend(process) :
            throw new PlatformNotSupportedException("No production profiling backend for this platform.");
        string tool = backend.Capabilities.Backend switch
        {
            "perf" => "perf",
            "etw" => "wpr",
            _ => "xcrun"
        };
        try
        {
            string[] versionArguments = OperatingSystem.IsMacOS() ? ["xctrace", "version"] :
                OperatingSystem.IsWindows() ? ["-help"] : ["--version"];
            (int code, string output, string error) = await Measurement.CommandAsync(tool, versionArguments, ct);
            if (code != 0)
            {
                throw new InvalidOperationException($"{tool} capability check failed: {error}");
            }

            if (!backend.Capabilities.Modes.Contains(options.ProfilerMode))
            {
                throw new ArgumentException($"Supported {tool} modes: {string.Join(", ", backend.Capabilities.Modes)}");
            }

            List<string> child = [];
            for (int i = 0; i < args.Length; i += 2)
            {
                if (args[i] is "--profile" or "--output")
                {
                    continue;
                }

                child.AddRange([args[i], args[i + 1]]);
            }

            if (!child.Contains("--mode", StringComparer.Ordinal))
            {
                child.AddRange(["--mode", "engine"]);
            }

            child.AddRange(["--profile", "smoke", "--output", Path.Combine(options.Output, "instrumented")]);
            object provenance = await Measurement.ProvenanceAsync(options, ct);
            await WriteJsonAsync(Path.Combine(options.Output, "provenance.json"),
                new { provenance, backend.Capabilities, version = output }, ct);
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing campaign executable.");
            if (Path.GetFileNameWithoutExtension(executable) == "dotnet")
            {
                child.Insert(0, typeof(Campaign).Assembly.Location);
            }

            ProfileResult result = await backend.CaptureAsync(new(executable, child, Environment.CurrentDirectory,
                new Dictionary<string, string>(StringComparer.Ordinal), options.Output, "capture", options.ProfilerMode,
                TimeSpan.FromSeconds(options.Timeout)), ct);
            await WriteJsonAsync(Path.Combine(options.Output, "profile.json"), result, ct);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            await WriteJsonAsync(Path.Combine(options.Output, "unavailable.json"), new
            {
                tool,
                options.ProfilerMode,
                diagnostic = failure.Message,
                remediation = "Verify trace permissions, event availability, and the installed profiler."
            }, ct);
            throw;
        }
    }

    internal static void Validate(IReadOnlyList<MeasurementRow> rows)
    {
        if (rows.Count == 0 || rows.Any(row => row.Iteration < 0 || row.Edges < 0 || row.Workload.Nodes < 1 ||
            row.Units < 0 || !double.IsFinite(row.Milliseconds) || row.Milliseconds < 0 ||
            row.Identity.Length != 64 || !row.Identity.All(char.IsAsciiHexDigitLower)))
        {
            throw new InvalidDataException("Empty or invalid measurement rows.");
        }
    }

    internal static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        string staged = path + ".tmp";
        await using (FileStream stream = new(staged, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, value, Json, ct);
        }

        File.Move(staged, path, overwrite: true);
    }

    private static async Task WriteSummaryAsync(string output, List<MeasurementRow> rows, CancellationToken ct)
    {
        List<string> lines =
        [
            "# Performance campaign", "",
            "| Class | Metric | Topology | Nodes | Jobs | N | Mean ms | Median ms | P95 ms | Median units/s |",
            "| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"
        ];
        List<string> csv = ["class,metric,topology,nodes,jobs,samples,mean_ms,median_ms,p95_ms,median_units_per_second"];
        foreach (IGrouping<(string Kind, string Metric, string Identity), MeasurementRow> group in rows.GroupBy(row => (row.Kind, row.Metric, row.Identity)))
        {
            MeasurementRow row = group.First();
            double[] samples = [.. group.Select(item => item.Milliseconds).Order()];
            double[] rates = [.. group.Where(item => item.UnitsPerSecond.HasValue).Select(item => item.UnitsPerSecond!.Value).Order()];
            string rate = rates.Length == 0 ? "-" : Median(rates).ToString("F3", CultureInfo.InvariantCulture);
            double median = Median(samples);
            double p95 = samples[(int)Math.Ceiling(samples.Length * 0.95) - 1];
            lines.Add(FormattableString.Invariant(
                $"| {row.Kind} | {row.Metric} | {row.Workload.Topology} | {row.Workload.Nodes} | {row.Workload.Jobs} | {samples.Length} | {samples.Average():F3} | {median:F3} | {p95:F3} | {rate} |"));
            csv.Add(FormattableString.Invariant(
                $"{row.Kind},{row.Metric},{row.Workload.Topology},{row.Workload.Nodes},{row.Workload.Jobs},{samples.Length},{samples.Average():F6},{median:F6},{p95:F6},{rate}"));
        }

        await File.WriteAllLinesAsync(Path.Combine(output, "summary.md"), lines, ct);
        await File.WriteAllLinesAsync(Path.Combine(output, "summary.csv"), csv, ct);
    }
    private static double Median(double[] sorted) => (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
}
