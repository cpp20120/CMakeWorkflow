using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Profiling.Historical;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Profiling.Tests;

internal static class HistoricalProductionTests
{
    private static DagFlowHistoricalOptions Options(string source, string output, bool resume = false) =>
        new(source, output, 3, 3, 1, Resume: resume);

    internal static async Task<string> RunAsync(string source, string root, string? inspectionCli = null)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = deadline.Token;
        string run = Directory.CreateDirectory(Path.Combine(root, "native-production")).FullName;
        await InterruptAsync(source, run, false, HistoricalCaptureBoundary.OutcomeCommitted, ct);
        HistoricalNumericalStore writer = await HistoricalNumericalStore.OpenAuthorityAsync(run, false, ct);
        HistoricalScheduleEvidence schedule = writer.Schedule;
        OrderedCommandJournal journal = new(run, historicalAuthority: true);
        await InspectAsync(run, "CommittedOutcome");
        OrderedCommandJournal.Entry first = journal.ReadHistoricalDispatch()[^1];
        Check(first.Intent.Label == schedule.Entries[0].Label && first.Outcome is { ReturnCode: 0, TimedOut: false } &&
              (await writer.ReadAdmissionAsync(ct))?.Evidence.Schedule == writer.ScheduleReferenceIdentity &&
              await writer.FindAsync(0, schedule.Entries[0].Kind, ct) is null &&
              await writer.ReadCompletionAsync(ct) is null,
            "The committed command and unpublished measurement were not distinguishable after termination.");
        CheckNoProjections(run);
        await RejectAsync(() =>
        {
            _ = new OrderedCommandJournal(run).ReadProjection(writable: true);
            return Task.FromResult(0);
        });

        await InterruptAsync(source, run, true, HistoricalCaptureBoundary.MeasurementsPublished, ct);
        await InspectAsync(run, "PartialDomainEvidence");
        List<HistoricalNumericalObservation> prefix = await ReadAsync(writer, ct);
        Check(prefix.Count == HistoricalNumericalBatch.MaxObservations && await writer.VerifySealAsync(ct) is null &&
              journal.ReadHistoricalDispatch().Single(entry => entry.Intent.Label == first.Intent.Label).Digest() ==
              first.Digest(),
            "Restart regrouped evidence or redispatched a completed measurement.");
        await RejectAsync(async () =>
        {
            _ = await writer.AppendAsync([prefix[0] with { RawSha256 = new('e', 64) }], ct);
            return 0;
        });
        CheckNoProjections(run);

        // A stray legacy completion must never make this resumable as a legacy run.
        string legacy = Path.Combine(run, "historical-completion.json");
        await File.WriteAllTextAsync(legacy, /*lang=json,strict*/ "{\"schemaVersion\":3}", ct);
        await RejectAsync(() => DagFlowHistoricalCapture.RunAsync(Options(source, run, true), ct));
        File.Delete(legacy);

        await InterruptAsync(source, run, true, HistoricalCaptureBoundary.MeasurementsSealed, ct);
        await InspectAsync(run, "PartialDomainEvidence");
        DocumentDescriptor seal = await writer.VerifySealAsync(ct)
                                  ?? throw new UnreachableException("The capture lost its committed seal.");
        Check(await writer.ReadCompletionAsync(ct) is null && await writer.IsCompleteAsync(ct),
            "Seal publication implied terminal success.");
        CheckNoProjections(run);

        if (inspectionCli is not null)
        {
            _ = await CampaignFaultFixture.RunAsync(inspectionCli, root, [
                "profile", "run-historical", "--source-dir", source,
                "--output", run, "--trials", "3", "--stat-trials", "3", "--jobs", "1", "--resume"
            ], ct);
        }
        else
        {
            Check(await DagFlowHistoricalCapture.RunAsync(Options(source, run, true), ct) == 0,
                "Native production could not publish terminal authority after restarting a sealed run.");
        }

        await InspectAsync(run, "Terminal");
        VerifiedHistoricalCompletion terminal = await writer.ReadCompletionAsync(ct)
                                                ?? throw new UnreachableException(
                                                    "The production capture did not retain native completion.");
        List<HistoricalNumericalObservation> rows = await ReadAsync(writer, ct);
        Check(terminal.Completion.ObservationCount == 144 && terminal.Completion.Seal.Document == seal.Id.Value &&
              rows.Count == 144 && terminal.Result.Executables.Count == 4 && terminal.Result.Periods.Count == 48 &&
              File.Exists(Path.Combine(run, "profiles", "o3-1-idle-burst", "perf.data")) && !File.Exists(legacy),
            "Native production lost observations, result evidence or external profiling artifacts.");
        for (int ordinal = 0; ordinal < rows.Count; ordinal++)
        {
            HistoricalScheduleItem item = schedule.Entries[ordinal];
            HistoricalNumericalObservation row = rows[ordinal];
            byte[] raw = await File.ReadAllBytesAsync(item.Kind == "time"
                ? Path.Combine(run, "logs", item.Label + ".stdout")
                : Path.Combine(run, item.Label + ".csv"), ct);
            bool values = item.Kind == "stat"
                ? row.Counters is { Count: 7 } &&
                  row.Counters[1] is { Value: 200, RunningPct: 100 } &&
                  row.Counters[^1] is { Value: 0, RunningPct: null } zero && double.IsNegative(zero.Value)
                : item.Scenario == "idle-burst"
                    ? row.Timing is { TimeUs: 40, P99Us: 90, MinUs: null }
                    : row.Timing is { TimeUs: 1000, MinUs: 800, MtasksS: 3 };
            Check(row.Ordinal == ordinal && row.RawSha256 == Convert.ToHexStringLower(SHA256.HashData(raw)) && values,
                "Production observation differs from the independently expected raw digest, values or placement.");
        }

        string summary = await File.ReadAllTextAsync(Path.Combine(run, "summary.json"), ct);
        JsonNode sample = JsonNode.Parse(summary)!.AsArray()
            .First(row => row!["scenario"]!.GetValue<string>() == "idle-burst")!;
        Check(sample["ipc"]!.GetValue<double>() == 2 && sample["time_us"]!.GetValue<double>() == 40 &&
              sample["min_trial_us"]!.GetValue<double>() == 40 && sample["max_trial_us"]!.GetValue<double>() == 40 &&
              sample["min_counter_running_pct"]!.GetValue<double>() == 100 &&
              sample["branch_miss_pct"]!.GetValue<double>() == 100.0 * 4 / 300 &&
              sample["cache_miss_pct"]!.GetValue<double>() == 100.0 * 6.25 / 500,
            "Production summary changed the expected numerical analysis.");

        foreach (string name in Projections)
        {
            File.Delete(Path.Combine(run, name));
        }

        Check(await DagFlowHistoricalCapture.RunAsync(Options(source, run, true), ct) == 0 &&
              summary == await File.ReadAllTextAsync(Path.Combine(run, "summary.json"), ct) &&
              (await writer.ReadCompletionAsync(ct))?.Descriptor == terminal.Descriptor,
            "Native completion or summary depended on a removed projection.");

        HistoricalScheduleItem stat = schedule.Entries.First(item => item.Kind == "stat");
        string csv = Path.Combine(run, stat.Label + ".csv");
        byte[] retained = await File.ReadAllBytesAsync(csv, ct);
        File.Delete(csv);
        try
        {
            _ = await DagFlowHistoricalCapture.RunAsync(Options(source, run, true), ct);
            throw new UnreachableException("Missing committed counter evidence was accepted.");
        }
        catch (FileNotFoundException)
        {
        }

        await File.WriteAllBytesAsync(csv, retained, ct);
        await File.AppendAllTextAsync(csv, "substitution", ct);
        await RejectAsync(() => DagFlowHistoricalCapture.RunAsync(Options(source, run, true), ct));
        await File.WriteAllBytesAsync(csv, retained, ct);
        Check((await writer.ReadCompletionAsync(ct))?.Descriptor == terminal.Descriptor,
            "Temporary corruption changed terminal authority.");

        string uncertain = Directory.CreateDirectory(Path.Combine(root, "native-uncertain")).FullName;
        await InterruptAsync(source, uncertain, false, HistoricalCaptureBoundary.MeasurementIntentCommitted, ct);
        await InspectAsync(uncertain, "UnknownExternalOutcome");
        OrderedCommandJournal uncertainJournal = new(uncertain, historicalAuthority: true);
        IReadOnlyList<OrderedCommandJournal.Entry> before = uncertainJournal.ReadHistoricalDispatch();
        await RejectAsync(() => DagFlowHistoricalCapture.RunAsync(Options(source, uncertain, true), ct));
        Check(before[^1].Outcome is null && before.Select(entry => entry.Digest())
                .SequenceEqual(uncertainJournal.ReadHistoricalDispatch().Select(entry => entry.Digest())),
            "An uncertain command was redispatched.");

        string failed = Path.Combine(root, "native-failed");
        string? previous = Environment.GetEnvironmentVariable("CMW_FAKE_FAIL");
        try
        {
            Environment.SetEnvironmentVariable("CMW_FAKE_FAIL", "1");
            try
            {
                _ = await DagFlowHistoricalCapture.RunAsync(Options(source, failed), ct);
                throw new UnreachableException("The failed fixture benchmark was accepted.");
            }
            catch (IOException error) when (error.Message.Contains("failed (23)", StringComparison.Ordinal))
            {
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CMW_FAKE_FAIL", previous);
        }

        await RejectAsync(() => DagFlowHistoricalCapture.RunAsync(Options(source, failed, true), ct));
        HistoricalNumericalStore failedStore = await HistoricalNumericalStore.OpenAuthorityAsync(failed, false, ct);
        Check((await ReadAsync(failedStore, ct)).Count == 0 && await failedStore.ReadCompletionAsync(ct) is null,
            "A failed command produced committed numerical evidence or completion.");
        Console.WriteLine(
            "Historical production passed native admission, bounded batches, analytical parity, four process interruptions, and verified terminal reopening.");
        return run;

        async Task InspectAsync(string selected, string expected)
        {
            if (inspectionCli is not null)
            {
                string json = await CampaignFaultFixture.RunAsync(inspectionCli, root,
                    ["profile", "inspect-historical", selected], ct);
                using JsonDocument inspection = JsonDocument.Parse(json);
                Check(inspection.RootElement.GetProperty("state").GetString() == expected, json);
            }
        }
    }

    private static readonly string[] Projections =
        ["manifest.json", "schedule.json", "summary.json", "timings.jsonl", "counters.jsonl", "commands.json"];

    private static void CheckNoProjections(string run)
    {
        Check(Projections.All(name => !File.Exists(Path.Combine(run, name))),
            "A production JSON projection appeared before terminal completion.");
    }

    private static async Task<List<HistoricalNumericalObservation>> ReadAsync(HistoricalNumericalStore store,
        CancellationToken ct)
    {
        List<HistoricalNumericalObservation> observations = [];
        await foreach (HistoricalNumericalObservation row in store.ReadAsync(ct))
        {
            observations.Add(row);
        }

        return observations;
    }

    internal static async Task RunChildAsync(string source, string run, bool resume)
    {
        using ManualResetEventSlim hold = new();
        string? boundary = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TEST_FAULT");
        string? marker = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TEST_MARKER");
        _ = await DagFlowHistoricalCapture.RunCoreAsync(Options(source, run, resume), null, default, fault: point =>
        {
            if (marker is not null && point.ToString() == boundary)
            {
                File.WriteAllText(marker, boundary);
                hold.Wait();
            }
        });
    }

    private static Task InterruptAsync(string source, string run, bool resume, HistoricalCaptureBoundary point,
        CancellationToken ct)
    {
        string launcher = Environment.ProcessPath ?? throw new UnreachableException("Missing process launcher.");
        string[] args = ["--historical-production-child", source, run, resume ? "resume" : "fresh"];
        if (string.Equals(Path.GetFileNameWithoutExtension(launcher), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            args = [Path.Combine(AppContext.BaseDirectory, "CMakeWorkflow.Profiling.Tests.dll"), .. args];
        }

        return CampaignFaultFixture.InterruptAsync(launcher, run, args, point.ToString(), ct);
    }

    private static async Task RejectAsync(Func<Task<int>> operation)
    {
        try
        {
            _ = await operation();
            throw new UnreachableException("Invalid production historical authority was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new UnreachableException(message);
        }
    }
}