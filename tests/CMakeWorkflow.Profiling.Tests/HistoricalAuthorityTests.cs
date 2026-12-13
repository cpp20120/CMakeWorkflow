using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Profiling.Historical;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Profiling.Tests;

internal static class HistoricalAuthorityTests
{
    private static readonly string[] Events =
    [
        "cycles:u", "instructions:u", "branches:u", "branch-misses:u", "cache-references:u", "cache-misses:u",
        "page-faults"
    ];

    private const long Finished = 639_320_000_000_000_000;

    internal static async Task RunAsync(string root)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = deadline.Token;
        string run = Directory.CreateDirectory(Path.Combine(root, "numerical-authority")).FullName;
        Fixture f = await InitializeAsync(run, ct);
        HistoricalNumericalStore writer = f.Store;
        HistoricalNumericalObservation[] even = [.. f.Rows.Where(row => row.Ordinal % 2 == 0)];
        HistoricalNumericalObservation[] odd = [.. f.Rows.Where(row => row.Ordinal % 2 != 0)];
        DocumentDescriptor first = await writer.AppendAsync(even, ct);
        await RejectAsync(() => writer.SealAsync(ct));
        await RejectAsync(() => writer.PublishCompletionAsync(Finished, ct));
        await RejectAsync(() => HistoricalNumericalStore.OpenAsync(run, false, ct));
        await RejectAsync(() => writer.PublishAdmissionAsync(f.Admission with { SourceIdentity = new('1', 64) }, ct));

        DocumentDescriptor second = await writer.AppendAsync(odd, ct);
        HistoricalNumericalTests.Check(await writer.VerifySealAsync(ct) is null,
            "A complete append implicitly published a seal.");

        string stdout = Path.Combine(run, "logs",
            f.Store.Schedule.Entries.First(item => item.Kind == "time").Label + ".stdout");
        byte[] raw = await File.ReadAllBytesAsync(stdout, ct);
        await File.AppendAllTextAsync(stdout, "substitution", ct);
        await RejectAsync(() => writer.SealAsync(ct));
        await File.WriteAllBytesAsync(stdout, raw, ct);

        string numerical = Path.Combine(run, "historical.numerical");
        string blob = Path.Combine(numerical, "blobs", first.Blob.Value);
        byte[] batch = await File.ReadAllBytesAsync(blob, ct);
        byte[] damaged = (byte[])batch.Clone();
        damaged[^1] ^= 1;
        await File.WriteAllBytesAsync(blob, damaged, ct);
        await RejectAsync(() => writer.SealAsync(ct));
        await File.WriteAllBytesAsync(blob, batch, ct);

        // Terminate after the seal blob is durable, but before its reference,
        // then after its authoritative commit. The journal must stay frozen.
        await InterruptAsync(run, "seal", StoreFault.BeforeCommit, ct);
        HistoricalNumericalStore reopened = await HistoricalNumericalStore.OpenAuthorityAsync(run, false, ct);
        HistoricalNumericalTests.Check(await reopened.VerifySealAsync(ct) is null && await reopened.IsCompleteAsync(ct),
            "Pre-commit termination created a seal or lost committed observations.");
        await RejectFrozenJournalAsync(f, ct);
        await InterruptAsync(run, "seal", StoreFault.AfterCommit, ct);
        reopened = await HistoricalNumericalStore.OpenAuthorityAsync(run, false, ct);
        DocumentDescriptor seal = await reopened.VerifySealAsync(ct)
                                  ?? throw new UnreachableException("Post-commit termination lost the seal.");

        Task<DocumentDescriptor> repeatedSeal = reopened.SealAsync(ct);
        Task<DocumentDescriptor> repeatedAppend = reopened.AppendAsync(even, ct);
        Task conflict = RejectAsync(() => reopened.AppendAsync([f.Rows[0], f.Rows[1]], ct));
        await Task.WhenAll(repeatedSeal, repeatedAppend, conflict);
        HistoricalNumericalTests.Check(await repeatedSeal == seal && await repeatedAppend == first,
            "Concurrent retries changed the sealed identity.");
        await RejectAsync(() => reopened.AppendAsync([f.Rows[0] with { RawSha256 = new('e', 64) }], ct));
        await RejectAsync(() => reopened.PublishResultAsync(Result(f, seal) with { Seal = f.Admission.Schedule }, ct));

        HistoricalResultEvidence result = Result(f, seal);
        await RejectAsync(() => reopened.PublishResultAsync(result with { Cpu = "substituted CPU" }, ct));
        _ = await reopened.PublishResultAsync(result, ct);
        await RejectAsync(() => reopened.PublishCompletionAsync(f.Admission.StartedUtcTicks - 1, ct));
        await InterruptAsync(run, "complete", StoreFault.BeforeCommit, ct);
        HistoricalNumericalTests.Check(await reopened.ReadCompletionAsync(ct) is null,
            "Pre-commit completion was discoverable.");
        await InterruptAsync(run, "complete", StoreFault.AfterCommit, ct);
        reopened = await HistoricalNumericalStore.OpenAuthorityAsync(run, false, ct);
        VerifiedHistoricalCompletion completion = await reopened.ReadCompletionAsync(ct)
                                                  ?? throw new UnreachableException(
                                                      "Post-commit termination lost completion.");
        HistoricalNumericalTests.Check(completion.Completion.ObservationCount == f.Rows.Length &&
                                       completion.Completion.Seal == Reference(seal) && completion.Descriptor ==
                                       await reopened.PublishCompletionAsync(Finished, ct),
            "Completion did not bind the seal or was not idempotent on reopen.");
        await RejectAsync(() => reopened.PublishCompletionAsync(Finished + 1, ct));

        DocumentStore documents = DocumentStore.OpenHistoricalAuthorityStore(numerical, null);
        _ = await documents.CollectAsync(ct);
        HistoricalNumericalTests.Check((await reopened.ReadCompletionAsync(ct))?.Descriptor == completion.Descriptor,
            "Garbage collection removed historical authority.");

        await RejectAsync(() => DocumentStore.OpenHistoricalNumericalStore(numerical, null).FindAsync(first.Id, ct));
        string completionBlob = Path.Combine(numerical, "blobs", completion.Descriptor.Blob.Value);
        byte[] completionFrame = await File.ReadAllBytesAsync(completionBlob, ct);
        await File.WriteAllBytesAsync(completionBlob, completionFrame[..^1], ct);
        await RejectAsync(() => reopened.ReadCompletionAsync(ct));
        await File.WriteAllBytesAsync(completionBlob, completionFrame, ct);

        string catalog = Path.Combine(numerical, "documents.sqlite");
        await ModifyAsync(catalog, sql => sql.CommandText = "DROP TRIGGER historical_reference_update;", ct);
        await ReplaceOrdinalAsync(catalog, second.Id, ct);
        await RejectAsync(() => reopened.ReadCompletionAsync(ct));
        await ReplaceOrdinalAsync(catalog, first.Id, ct);

        string journal = Path.Combine(run, "commands.native", "journal.sqlite");
        await ModifyAsync(journal, sql => sql.CommandText = """
                                                            DROP TRIGGER historical_fence_historical_terminal_update;
                                                            UPDATE historical_terminal SET digest=lower(hex(zeroblob(32)));
                                                            """, ct);
        await RejectAsync(() => reopened.ReadCompletionAsync(ct));
        await ModifyAsync(catalog, sql => sql.CommandText = """
                                                            DROP TRIGGER historical_reference_delete;
                                                            DELETE FROM retention WHERE name='numerical/00000';
                                                            """, ct);
        await RejectAsync(() => reopened.VerifySealAsync(ct));
        await RejectAsync(() => reopened.AppendAsync(even, ct));

        string wrong = Directory.CreateDirectory(Path.Combine(root, "numerical-wrong-outcome")).FullName;
        Fixture invalid = await InitializeAsync(wrong, ct, wrongCommand: true, measurementsOnly: true);
        _ = await invalid.Store.AppendAsync(invalid.Rows, ct);
        await RejectAsync(() => invalid.Store.SealAsync(ct));

        string other = Directory.CreateDirectory(Path.Combine(root, "numerical-wrong-values")).FullName;
        Fixture wrongValues = await InitializeAsync(other, ct, measurementsOnly: true);
        int signed = Array.FindIndex(wrongValues.Rows, row => row.Timing is { TimeUs: 0 });
        HistoricalNumericalObservation observed = wrongValues.Rows[signed];
        wrongValues.Rows[signed] = observed with { Timing = observed.Timing! with { TimeUs = 0.0 } };
        _ = await wrongValues.Store.AppendAsync(wrongValues.Rows, ct);
        await RejectAsync(() => wrongValues.Store.SealAsync(ct));

        await ModifyAsync(catalog, sql => sql.CommandText = "PRAGMA user_version=12;", ct);
        await RejectAsync(() => HistoricalNumericalStore.OpenAuthorityAsync(run, false, ct));

        string raceRoot = Directory.CreateDirectory(Path.Combine(root, "numerical-append-seal-race")).FullName;
        Fixture race = await InitializeAsync(raceRoot, ct, measurementsOnly: true);
        await CheckConcurrentSealAsync(race, ct);

        Console.WriteLine(
            "Historical authority passed journal and value binding, concurrent seal/append, restart, retention, and four process commit interruptions.");
    }

    private static async Task CheckConcurrentSealAsync(Fixture f, CancellationToken ct)
    {
        _ = await f.Store.AppendAsync(f.Rows[..24], ct);
        using ManualResetEventSlim release = new();
        TaskCompletionSource appendHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HistoricalNumericalStore appender = await HistoricalNumericalStore.OpenAuthorityAsync(f.Run, false, ct, point =>
        {
            if (point == StoreFault.BeforeCommit)
            {
                appendHeld.SetResult();
                release.Wait(ct);
            }
        });
        Task<DocumentDescriptor> append = Task.Run(() => appender.AppendAsync(f.Rows[24..], ct), ct);
        try
        {
            await appendHeld.Task.WaitAsync(ct);
            Task<DocumentDescriptor> competingSeal = f.Store.SealAsync(ct);
            HistoricalNumericalTests.Check(!competingSeal.IsCompleted,
                "Seal bypassed the committing append's store lease.");
            release.Set();
            _ = await append;
            HistoricalNumericalTests.Check(await competingSeal == await f.Store.VerifySealAsync(ct),
                "The seal did not observe the complete append committed under the lease.");
        }
        finally
        {
            release.Set();
        }
    }

    private static async Task ReplaceOrdinalAsync(string catalog, DocumentId id, CancellationToken ct)
    {
        using SqliteConnection connection =
            new(new SqliteConnectionStringBuilder { DataSource = catalog, Pooling = false }.ToString());
        await connection.OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE retention SET document=$id WHERE name='numerical/00000';";
        _ = command.Parameters.AddWithValue("$id", id.Value);
        _ = await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task RejectFrozenJournalAsync(Fixture f, CancellationToken ct)
    {
        await RejectAsync(() =>
        {
            _ = new OrderedCommandJournal(f.Run).ReadProjection(writable: true);
            return Task.CompletedTask;
        });
        try
        {
            await f.RecordAsync("after-freeze", ["fixture"], "fixture", null, ct);
            throw new UnreachableException("Frozen journal accepted another intent.");
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
        }
    }

    private static async Task<Fixture> InitializeAsync(string run, CancellationToken ct, bool wrongCommand = false,
        bool measurementsOnly = false)
    {
        string source = Path.Combine(Directory.CreateDirectory(Path.Combine(run, "source")).FullName, "fixture.cpp");
        const string input = "historical source fixture\n";
        await File.WriteAllTextAsync(source, input, ct);
        string fileSha = OrderedCommandJournal.Hash(input);
        JsonObject sourceHashes = new() { ["fixture.cpp"] = fileSha };
        string sourceIdentity = HistoricalSchedule.Hash(sourceHashes.ToJsonString());
        DagFlowHistoricalOptions options = new(run, run, TimingTrials: 1, StatTrials: 1, Seeds: [42],
            ScheduleStrategy: "shuffle-global", ShuffleScope: "global");
        JsonObject projection = HistoricalSchedule.Create(options, sourceIdentity);
        HistoricalScheduleEvidence schedule = HistoricalSchedule.ToNative(projection, options, sourceIdentity, "0",
            HistoricalSchedule.Hash(projection.ToJsonString() + "\n"));

        OrderedCommandJournal legacy = new(run);
        legacy.Initialize();
        legacy.BindHistoricalSchedule(await HistoricalScheduleDocuments.PublishAsync(run, schedule, ct),
            previous: null);
        HistoricalNumericalStore store = await HistoricalNumericalStore.OpenAuthorityAsync(run, true, ct);
        HistoricalAdmissionEvidence admission = new(store.ScheduleReferenceIdentity, schedule.PublicSha256,
            schedule.MeasurementSetSha256, sourceIdentity, [new("fixture.cpp", fileSha)], Finished - 10_000_000,
            "fixture source", "fixture build", "mimalloc", false, false, Events, "cycles:u", "dwarf,16384",
            "saved order");
        DocumentDescriptor admitted = await store.PublishAdmissionAsync(admission, ct);
        HistoricalNumericalTests.Check((await store.ReadAdmissionAsync(ct))?.Descriptor == admitted,
            "Native admission did not round trip.");
        _ = Directory.CreateDirectory(Path.Combine(run, "logs"));
        HistoricalNumericalObservation[] observations = new HistoricalNumericalObservation[schedule.Entries.Count];
        Fixture fixture = new(run, store, admitted, admission, observations);
        await fixture.RecordAsync("cpu", ["lscpu"], "fixture CPU", null, ct);
        await fixture.RecordAsync("compiler", ["clang++", "--version"], "fixture compiler", null, ct);
        await fixture.RecordAsync("perf-version", ["perf", "version", "--build-options"], "fixture perf", null, ct);
        for (int ordinal = 0; ordinal < observations.Length; ordinal++)
        {
            HistoricalScheduleItem item = schedule.Entries[ordinal];
            string binary = Path.Combine(run, "build", item.Profile, "dagflow-stress-bench");
            string[] invocation =
            [
                "taskset", "-c", "0", binary, "--workers",
                item.Workers.ToString(CultureInfo.InvariantCulture), "--scenario", item.Scenario
            ];
            if (wrongCommand && ordinal == 0)
            {
                invocation[^1] = "wrong-scenario";
            }

            if (item.Kind == "stat")
            {
                string csv = Path.Combine(run, item.Label + ".csv");
                string[] argv =
                    ["perf", "stat", "-x", ";", "-o", csv, "-e", string.Join(',', Events), "--", .. invocation];
                await fixture.RecordAsync(item.Label, argv, "", (csv, HistoricalNumericalTests.Perf), ct);
                observations[ordinal] = new(ordinal, OrderedCommandJournal.Hash(HistoricalNumericalTests.Perf), null,
                [
                    new(HistoricalCounterKind.Cycles, 10.25, 0), new(HistoricalCounterKind.Instructions, 20.5, null),
                    new(HistoricalCounterKind.Branches, 40, 99.25), new(HistoricalCounterKind.BranchMisses, 2, null),
                    new(HistoricalCounterKind.CacheReferences, 16, null),
                    new(HistoricalCounterKind.CacheMisses, 4, null),
                    new(HistoricalCounterKind.PageFaults, 0, null)
                ]);
            }
            else
            {
                bool idle = item.Scenario == "idle-burst";
                string stdout = item.Scenario +
                                (idle
                                    ? " p50=-0 p99=0 max=1.5\r\n"
                                    : " median=0.25 min=0.125 max=2 throughput=1.125\r\n");
                await fixture.RecordAsync(item.Label, invocation, stdout, null, ct);
                observations[ordinal] = new(ordinal, OrderedCommandJournal.Hash(stdout),
                    idle ? new(-0.0, 1.5, null, 0, null) : new(250, 2000, 125, null, 1.125), null);
            }
        }

        if (measurementsOnly)
        {
            return fixture;
        }

        foreach (string profile in schedule.Entries.Select(item => item.Profile).Distinct(StringComparer.Ordinal))
        {
            string path = Path.Combine(run, "build", profile, "dagflow-stress-bench");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, profile, ct);
        }

        foreach ((string profile, int workerCount, string scenario) in schedule.Entries
                     .Select(item => (item.Profile, item.Workers, item.Scenario)).Distinct())
        {
            string workers = workerCount.ToString(CultureInfo.InvariantCulture);
            string label = profile + "-" + workers + "-" + scenario;
            string data = Path.Combine(run, "profiles", label, "perf.data");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(data)!);
            string binary = Path.Combine(run, "build", profile, "dagflow-stress-bench");
            await fixture.RecordAsync("periodic-record-" + label, [
                "perf", "record", "-o", data, "-e", "cycles:u", "-c",
                "10000", "--call-graph", "dwarf,16384", "--", "taskset", "-c", "0", binary, "--workers", workers,
                "--scenario", scenario
            ], "", (data, "perf fixture payload"), ct);
            foreach (string step in new[] { "periodic-flat-", "periodic-callgraph-", "periodic-flame-" })
            {
                await fixture.RecordAsync(step + label,
                    ["perf", step == "periodic-flame-" ? "script" : "report", "-i", data],
                    "report fixture", null, ct);
            }
        }

        return fixture;
    }

    private static HistoricalDocumentReference Reference(DocumentDescriptor descriptor) =>
        new(descriptor.Id.Value, descriptor.Blob.Value);

    private static HistoricalResultEvidence Result(Fixture f, DocumentDescriptor seal) => new(Reference(f.Admitted),
        Reference(seal),
        "fixture CPU", "fixture compiler", "fixture perf",
        [
            .. f.Store.Schedule.Entries.Select(item => item.Profile).Distinct(StringComparer.Ordinal)
                .Select(profile => new HistoricalExecutable(profile, false,
                    new("build/" + profile + "/dagflow-stress-bench", OrderedCommandJournal.Hash(profile))))
        ],
        "period-weighted sampling",
        [
            .. f.Store.Schedule.Entries.Select(item => new HistoricalSamplingPeriod(
                string.Create(CultureInfo.InvariantCulture, $"{item.Profile}-{item.Workers}-{item.Scenario}"), false,
                10_000)).Distinct()
        ], null);

    private static Task InterruptAsync(string run, string operation, StoreFault point, CancellationToken ct)
    {
        string launcher = Environment.ProcessPath ?? throw new UnreachableException("Missing process launcher.");
        string[] child = string.Equals(Path.GetFileNameWithoutExtension(launcher), "dotnet",
            StringComparison.OrdinalIgnoreCase)
            ?
            [
                Path.Combine(AppContext.BaseDirectory, "CMakeWorkflow.Profiling.Tests.dll"),
                "--historical-authority-child", run, operation
            ]
            : ["--historical-authority-child", run, operation];
        return CampaignFaultFixture.InterruptAsync(launcher, run, child, point.ToString(), ct);
    }

    internal static async Task RunChildAsync(string run, string operation)
    {
        using ManualResetEventSlim hold = new();
        string? sought = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TEST_FAULT");
        string? marker = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TEST_MARKER");
        HistoricalNumericalStore store = await HistoricalNumericalStore.OpenAuthorityAsync(run, false, default, point =>
        {
            if (marker is not null && sought == point.ToString())
            {
                File.WriteAllText(marker, sought);
                hold.Wait();
            }
        });
        _ = operation == "seal"
            ? await store.SealAsync(default)
            : await store.PublishCompletionAsync(Finished, default);
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try
        {
            await action();
            throw new UnreachableException("Invalid historical authority was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static async Task ModifyAsync(string path, Action<SqliteCommand> configure, CancellationToken ct)
    {
        using SqliteConnection connection =
            new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        configure(command);
        _ = await command.ExecuteNonQueryAsync(ct);
    }

    private sealed record Fixture(
        string Run,
        HistoricalNumericalStore Store,
        DocumentDescriptor Admitted,
        HistoricalAdmissionEvidence Admission,
        HistoricalNumericalObservation[] Rows)
    {
        private readonly OrderedCommandJournal journal = new(Run, historicalAuthority: true);
        private int sequence;

        internal async Task RecordAsync(string label, string[] argv, string stdout,
            (string Path, string Content)? declared,
            CancellationToken ct)
        {
            OrderedCommandJournal.Intent intent = OrderedCommandJournal.Prepare(label, argv[0], argv.Skip(1), Run,
                Store.Schedule.TimeoutSeconds, declared?.Path, new Dictionary<string, string>(StringComparer.Ordinal)
                { ["LC_ALL"] = "C", ["DEBUGINFOD_URLS"] = "" }, captureLogs: true);
            journal.Append(intent, sequence++);
            await File.WriteAllTextAsync(Path.Combine(Run, "logs", label + ".stdout"), stdout, ct);
            await File.WriteAllTextAsync(Path.Combine(Run, "logs", label + ".stderr"), "", ct);
            if (declared is { } artifact)
            {
                await File.WriteAllTextAsync(artifact.Path, artifact.Content, ct);
            }

            journal.Complete(intent, new(0, false, 0.01, OrderedCommandJournal.Hash(stdout),
                OrderedCommandJournal.Hash(""),
                declared is { } output ? OrderedCommandJournal.Hash(output.Content) : null), sequence);
        }
    }
}