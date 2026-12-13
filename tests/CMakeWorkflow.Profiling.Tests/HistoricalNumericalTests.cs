using System.Diagnostics;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Profiling.Historical;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Profiling.Tests;

internal static class HistoricalNumericalTests
{
    internal const string Perf = """
                                 10.25;;cycles:u;0;0%
                                 20.5;;instructions:u;0;
                                 40;;branches:u;0;99.25%
                                 2;;branch-misses:u;0;
                                 16;;cache-references:u;0;
                                 4;;cache-misses:u;0;
                                 0;;page-faults:u;0;
                                 """;

    internal static async Task RunAsync(string root)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        string run = Directory.CreateDirectory(Path.Combine(root, "numerical")).FullName;
        HistoricalScheduleEvidence admitted = await AdmitAsync(run, 6, 42, ct);
        HistoricalNumericalStore writer = await HistoricalNumericalStore.OpenAsync(run, true, ct);
        HistoricalNumericalObservation[] rows = [.. admitted.Entries.Select(Observation)];
        Check(rows.Length == 288, "The fixture must exercise two full batches and a tail.");

        CheckParsers();
        await RejectAsync(() => writer.AppendAsync([rows[0], rows[0]], ct));
        await RejectAsync(() => writer.AppendAsync(rows[..129], ct));
        HistoricalNumericalObservation wrongKind = rows.First(row => row.Timing is null) with
        {
            Ordinal = FindTiming(admitted)
        };
        await RejectAsync(() => writer.AppendAsync([wrongKind], ct));
        HistoricalNumericalObservation timing = rows[FindTiming(admitted)];
        await RejectAsync(() =>
            writer.AppendAsync([timing with { Timing = timing.Timing! with { TimeUs = double.NaN } }], ct));
        HistoricalNumericalObservation stat = rows.First(row => row.Timing is null);
        await RejectAsync(() =>
            writer.AppendAsync([stat with { Counters = Enumerable.Repeat(stat.Counters![0], 7).ToArray() }], ct));

        DocumentDescriptor first = await writer.AppendAsync(rows[..128], ct);
        Check(first == await writer.AppendAsync(rows[..128], ct), "Repeated batch changed its identity.");
        Check(!await writer.IsCompleteAsync(ct), "A prefix was considered complete.");
        await RejectAsync(() => writer.AppendAsync([rows[127] with { RawSha256 = new('d', 64) }, rows[128]], ct));
        Check(await writer.FindAsync(128, admitted.Entries[128].Kind, ct) is null, "Conflict exposed a partial batch.");

        HistoricalNumericalStore faulted = await HistoricalNumericalStore.OpenAsync(run, false, ct, point =>
        {
            if (point == StoreFault.BeforeCommit)
            {
                throw new IOException("injected before commit");
            }
        });
        try
        {
            _ = await faulted.AppendAsync(rows[128..256], ct);
            throw new UnreachableException("The pre-commit fault was missed.");
        }
        catch (IOException error) when (error.Message == "injected before commit")
        {
        }

        string launcher = Environment.ProcessPath ?? throw new UnreachableException("Missing process launcher.");
        string[] child = string.Equals(Path.GetFileNameWithoutExtension(launcher), "dotnet",
            StringComparison.OrdinalIgnoreCase)
            ?
            [
                Path.Combine(AppContext.BaseDirectory, "CMakeWorkflow.Profiling.Tests.dll"),
                "--numerical-publish-child", run
            ]
            : ["--numerical-publish-child", run];
        await CampaignFaultFixture.InterruptAsync(launcher, run, child, nameof(StoreFault.BeforeCommit), ct);
        HistoricalNumericalStore reopened = await HistoricalNumericalStore.OpenAsync(run, false, ct);
        Check(await reopened.FindAsync(128, admitted.Entries[128].Kind, ct) is null &&
              await reopened.FindAsync(127, admitted.Entries[127].Kind, ct) is not null,
            "The pre-commit process termination changed authoritative references.");

        await CampaignFaultFixture.InterruptAsync(launcher, run, child, nameof(StoreFault.AfterCommit), ct);
        reopened = await HistoricalNumericalStore.OpenAsync(run, false, ct);
        Check(await reopened.FindAsync(128, admitted.Entries[128].Kind, ct) is not null &&
              !await reopened.IsCompleteAsync(ct), "Post-commit restart did not see exactly the published prefix.");
        _ = await reopened.AppendAsync(rows[128..256], ct);
        Check(!await reopened.IsCompleteAsync(ct), "Retry duplicated data or completed an unfinished measurement set.");
        _ = await reopened.AppendAsync(rows[256..], ct);
        Check(await reopened.IsCompleteAsync(ct), "Complete evidence was rejected.");
        string numericalRoot = Path.Combine(run, "historical.numerical");
        await RejectAsync(() => DocumentStore.OpenExistingCampaignStore(numericalRoot).FindAsync(first.Id, ct));
        _ = await DocumentStore.OpenHistoricalNumericalStore(numericalRoot, null).CollectAsync(ct);
        Check(await reopened.IsCompleteAsync(ct), "Collection removed a retained numerical batch.");

        List<int> observed = [];
        List<JsonObject> timings = [];
        List<JsonObject> counters = [];
        await foreach (HistoricalNumericalObservation row in reopened.ReadAsync(ct))
        {
            observed.Add(row.Ordinal);
            (row.Timing is null ? counters : timings).Add(HistoricalNumericalProjection.Row(admitted, row));
        }

        Check(observed.SequenceEqual(Enumerable.Range(0, rows.Length)),
            "Ordered enumeration changed sample placement.");
        JsonArray summary = DagFlowHistoricalCapture.Summarize(timings, counters);
        JsonNode sample = summary.Single(row => row!["profile"]!.GetValue<string>() == "o3-lto" &&
                                                row["scenario"]!.GetValue<string>() == "idle-burst" &&
                                                row["workers"]!.GetValue<int>() == 1)!;
        Check(sample["time_us"]!.GetValue<double>() == 85 && sample["min_trial_us"]!.GetValue<double>() == 80 &&
              sample["max_trial_us"]!.GetValue<double>() == 90 && sample["p99_us"]!.GetValue<double>() == 90 &&
              sample["ipc"]!.GetValue<double>() == 2 && sample["branch_miss_pct"]!.GetValue<double>() == 5 &&
              sample["cache_miss_pct"]!.GetValue<double>() == 25 &&
              sample["min_counter_running_pct"]!.GetValue<double>() == 0 &&
              sample["paired_time_change_pct"]!.GetValue<double>() == 100,
            "Native roundtrip changed the independent summary expectations.");

        string alternate = Directory.CreateDirectory(Path.Combine(root, "numerical-other-seed")).FullName;
        _ = await AdmitAsync(alternate, 6, 1337, ct);
        Directory.Move(Path.Combine(run, "historical.numerical"), Path.Combine(alternate, "historical.numerical"));
        await RejectAsync(() => HistoricalNumericalStore.OpenAsync(alternate, false, ct));
        Directory.Move(Path.Combine(alternate, "historical.numerical"), Path.Combine(run, "historical.numerical"));

        string blob = Path.Combine(run, "historical.numerical", "blobs", first.Blob.Value);
        byte[] frame = await File.ReadAllBytesAsync(blob, ct);
        frame[^1] ^= 1;
        await File.WriteAllBytesAsync(blob, frame, ct);
        await RejectAsync(() => reopened.FindAsync(0, admitted.Entries[0].Kind, ct));
        File.Delete(blob);
        try
        {
            _ = await reopened.IsCompleteAsync(ct);
            throw new UnreachableException("A missing payload passed validation.");
        }
        catch (FileNotFoundException)
        {
        }

        frame[^1] ^= 1;
        await File.WriteAllBytesAsync(blob, frame, ct);
        string catalog = Path.Combine(run, "historical.numerical", "documents.sqlite");
        using SqliteConnection connection =
            new(new SqliteConnectionStringBuilder { DataSource = catalog, Pooling = false }.ToString());
        await connection.OpenAsync(ct);
        using SqliteCommand sql = connection.CreateCommand();
        sql.CommandText = "DELETE FROM retention WHERE name='numerical/00000';";
        _ = await sql.ExecuteNonQueryAsync(ct);
        await RejectAsync(() => reopened.IsCompleteAsync(ct));
        Console.WriteLine(
            "Historical numerical batch identity, corruption, ordering, restart and process commit boundaries passed.");
    }

    internal static async Task PublishChildAsync(string run)
    {
        using ManualResetEventSlim hold = new();
        string? sought = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TEST_FAULT");
        string? marker = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TEST_MARKER");
        HistoricalNumericalStore store = await HistoricalNumericalStore.OpenAsync(run, false, default, point =>
        {
            if (marker is not null && sought == point.ToString())
            {
                File.WriteAllText(marker, sought);
                hold.Wait();
            }
        });
        _ = await store.AppendAsync(
            [.. Enumerable.Range(128, 128).Select(i => Observation(store.Schedule.Entries[i], i))], default);
    }

    internal static async Task<HistoricalScheduleEvidence> AdmitAsync(string run, int trials, uint seed,
        CancellationToken ct)
    {
        string source = new('a', 64);
        DagFlowHistoricalOptions options = new(run, run, TimingTrials: trials, StatTrials: trials,
            Seeds: [seed], ScheduleStrategy: "shuffle-global", ShuffleScope: "global");
        JsonObject projection = HistoricalSchedule.Create(options, source);
        HistoricalScheduleEvidence schedule = HistoricalSchedule.ToNative(projection, options, source, "0",
            HistoricalSchedule.Hash(projection.ToJsonString() + "\n"));
        OrderedCommandJournal journal = new(run);
        journal.Initialize();
        journal.BindHistoricalSchedule(await HistoricalScheduleDocuments.PublishAsync(run, schedule, ct),
            previous: null);
        return schedule;
    }

    internal static HistoricalNumericalObservation Observation(HistoricalScheduleItem item, int ordinal)
    {
        string provenance = new('c', 64);
        return item.Kind == "stat" ? new(ordinal, provenance, null, HistoricalNumericalProjection.ParseCounters(Perf))
            : item.Scenario == "idle-burst" ? new(ordinal, provenance, new(
                (40 + item.Trial) * (item.Profile == "o3-lto" ? 2 : 1), 100, null, 90, null), null)
            : new(ordinal, provenance, new(1000 + item.Trial, 1200, 800, null, 3.125), null);
    }

    private static int FindTiming(HistoricalScheduleEvidence schedule) =>
        Enumerable.Range(0, schedule.Entries.Count).First(i => schedule.Entries[i].Kind == "time");

    private static void CheckParsers()
    {
        HistoricalTiming idle =
            HistoricalNumericalProjection.ParseTiming("idle-burst p50=-0 p99=0 max=1.5", "idle-burst");
        HistoricalTiming other =
            HistoricalNumericalProjection.ParseTiming("hot median=0.125 min=0.001 max=2 throughput=1.125", "hot");
        Check(double.IsNegative(idle.TimeUs) && idle.P99Us == 0 && idle.MinUs is null && idle.MtasksS is null &&
              other is { TimeUs: 125, MinUs: 1, MaxUs: 2000, P99Us: null, MtasksS: 1.125 },
            "Timing units or optional fields changed.");
        IReadOnlyList<HistoricalCounter> counters = HistoricalNumericalProjection.ParseCounters(Perf);
        Check(counters[0] is { Value: 10.25, RunningPct: 0 } && counters[1] is { Value: 20.5, RunningPct: null } &&
              counters[2].RunningPct == 99.25 && counters[^1].Kind == HistoricalCounterKind.PageFaults,
            "Perf normalization, fractional counts or percentages changed.");
    }

    private static async Task RejectAsync(Func<Task> operation)
    {
        try
        {
            await operation();
            throw new UnreachableException("Invalid historical numerical evidence was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    internal static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new UnreachableException(message);
        }
    }
}