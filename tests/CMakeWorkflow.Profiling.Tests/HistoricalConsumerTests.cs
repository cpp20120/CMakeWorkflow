using System.Diagnostics;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.History.Models;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Profiling.Historical;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Profiling.Tests;

internal static class HistoricalConsumerTests
{
    internal static async Task RunAsync(string source, string root, string native)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(4));
        CancellationToken ct = deadline.Token;
        await CheckConsumersAsync(root, native, ct);
        await CheckSeriesAsync(source, root, ct);
        await CheckMigrationAsync(source, root, ct);
        Console.WriteLine(
            "Historical native consumers passed discovery, explicit import, rendering, seed series and offline migration.");
    }

    private static async Task CheckConsumersAsync(string root, string native, CancellationToken ct)
    {
        string summary = await File.ReadAllTextAsync(Path.Combine(native, "summary.json"), ct);
        string rendered = Path.Combine(native, "profiles", "o3-1-idle-burst", "flamegraph.json");
        DeleteProjections(native);
        File.Delete(rendered);
        using HistoryStore history = new(Path.Combine(root, "consumer-history.sqlite"));
        _ = await history.ImportAsync(native, true, ct: ct);
        HistoryRun original = history.Runs(10, null, null, null, null, null, ct: ct).Single();
        List<HistoryMeasurement> rows = history.Metrics(original.Id, null, null, null, ct: ct);
        Check(rows.Count > 144 && rows.Any(row => row is { Metric: "time_us", Unit: "us", Value: 40 }) &&
              rows.Any(row => row is { Metric: "mtasks_s", Unit: "Mtasks/s", Value: 3 }),
            "Native History changed values or units.");
        Check(!File.Exists(Path.Combine(native, "manifest.json")), "Native History regenerated projections.");
        Check((await history.ImportAsync(HistoricalNumericalStore.CatalogPath(native), false, ct: ct))
            .Contains("unchanged 1", StringComparison.Ordinal),
            "Explicit native marker import changed History identity.");
        Check(await DagFlowHistoricalReport.RenderAsync(native, ct) == 0 &&
              await File.ReadAllTextAsync(Path.Combine(native, "summary.json"), ct) == summary && File.Exists(rendered),
            "Native rendering depended on metadata or flamegraph projections.");

        string legacy = Path.Combine(native, HistoricalNumericalStore.LegacyMarkerName);
        await File.WriteAllTextAsync(legacy, /*lang=json,strict*/ "{\"schemaVersion\":3,\"status\":\"succeeded\"}", ct);
        await RejectAsync(() => history.ImportAsync(native, false, ct: ct));
        await RejectAsync(() => DagFlowHistoricalReport.RenderAsync(native, ct));
        File.Delete(legacy);

        (HistoricalNumericalStore store, VerifiedHistoricalCompletion? completed) =
            await HistoricalNumericalStore.ReadAuthorityAsync(native, null, ct);
        string blob = Path.Combine(native, HistoricalNumericalStore.NamespaceName, "blobs",
            completed!.Descriptor.Blob.Value);
        byte[] retained = await File.ReadAllBytesAsync(blob, ct);
        await File.WriteAllBytesAsync(blob, retained[..^1], ct);
        await RejectAsync(() => history.ImportAsync(native, false, ct: ct));
        await RejectAsync(() => DagFlowHistoricalReport.RenderAsync(native, ct));
        await File.WriteAllBytesAsync(blob, retained, ct);
        Check((await store.ReadCompletionAsync(ct))?.Descriptor == completed.Descriptor &&
              history.Metrics(original.Id, null, null, null, ct: ct).SequenceEqual(rows),
            "Rejected native corruption changed the History index.");
    }

    private static async Task CheckSeriesAsync(string source, string root, CancellationToken ct)
    {
        string run = Path.Combine(root, "native-series");
        DagFlowHistoricalOptions options = new(source, run, 1, 1, 1, Seeds: [42, 1337],
            ShuffleAlgorithm: "pcg64", ScheduleStrategy: "balanced-blocks");
        Check(await DagFlowHistoricalCapture.RunAsync(options, ct) == 0, "Native series capture failed.");
        HistoricalSeriesStore series = await HistoricalSeriesStore.OpenAsync(run, null, null, ct);
        Check(await series.IsCompleteAsync(ct) && !File.Exists(Path.Combine(run, "experiments.json")),
            "The historical series retained a legacy parent authority or no completion.");
        string first = series.ChildRoot(0);
        string second = series.ChildRoot(1);
        DeleteProjections(first);
        DeleteProjections(second);
        Check(await DagFlowHistoricalCapture.RunAsync(options with { Resume = true }, ct) == 0,
            "The native parent could not resume without child projections.");
        using HistoryStore history = new(Path.Combine(root, "series-history.sqlite"));
        _ = await history.ImportAsync(run, true, ct: ct);
        Check(history.Runs(10, null, null, null, null, null, ct: ct).Count == 2,
            "Native series discovery pooled or skipped children.");

        string hidden = second + ".saved";
        Directory.Move(second, hidden);
        try
        {
            await RejectAsync(() => DagFlowHistoricalCapture.RunAsync(options with { Resume = true }, ct));
            await RejectAsync(() => history.ImportAsync(run, true, ct: ct));
        }
        finally
        {
            Directory.Move(hidden, second);
        }

        await RejectAsync(() =>
            DagFlowHistoricalCapture.RunAsync(options with { Resume = true, Seeds = [1337, 42] }, ct));
        Check(history.Runs(10, null, null, null, null, null, ct: ct).Count == 2,
            "Rejected series evidence changed History.");
    }

    private static async Task CheckMigrationAsync(string source, string root, CancellationToken ct)
    {
        string run = Path.Combine(root, "legacy-migration");
        DagFlowHistoricalOptions legacy = new(source, run, 1, 1, 1);
        Check(await DagFlowHistoricalCapture.RunCoreAsync(legacy, null, ct, legacySeedChild: true) == 0,
            "Legacy fixture capture failed.");
        using HistoryStore history = new(Path.Combine(root, "migration-history.sqlite"));
        _ = await history.ImportAsync(run, false, ct: ct);
        HistoryRun before = history.Runs(10, null, null, null, null, null, ct: ct).Single();
        List<HistoryMeasurement> beforeRows = history.Metrics(before.Id, null, null, null, ct: ct);
        string plan = Path.Combine(root, "production.plan");
        string backup = Path.Combine(root, "production.backup");
        string approval = await HistoricalProductionMigration.PlanAsync(run, plan, ct);
        Check(HistoricalProductionMigration.IsPlan(plan),
            "The CLI would route the approved plan to a different migration.");
        await RejectAsync(() => HistoricalProductionMigration.ApplyAsync(run, plan, new('0', 64), backup, NoFault, ct));
        string marker = Path.Combine(run, HistoricalNumericalStore.LegacyMarkerName);
        byte[] archivedMarker = await File.ReadAllBytesAsync(marker, ct);
        await File.AppendAllTextAsync(marker, " ", ct);
        await RejectAsync(() => HistoricalProductionMigration.ApplyAsync(run, plan, approval, backup, NoFault, ct));
        await File.WriteAllBytesAsync(marker, archivedMarker, ct);

        await InterruptMigrationAsync(run, plan, approval, backup, "historical-native-before-commit", ct);
        Check(!HistoricalNumericalStore.IsNativeRun(run) &&
              (await history.ImportAsync(run, false, ct: ct)).Contains("unchanged 1", StringComparison.Ordinal),
            "Pre-commit interruption changed legacy authority.");
        string backupMarker = Path.Combine(backup, HistoricalNumericalStore.LegacyMarkerName);
        await File.AppendAllTextAsync(backupMarker, " ", ct);
        await RejectAsync(() => HistoricalProductionMigration.ApplyAsync(run, plan, approval, backup, NoFault, ct));
        await File.WriteAllBytesAsync(backupMarker, archivedMarker, ct);

        await InterruptMigrationAsync(run, plan, approval, backup, "historical-native-after-commit", ct);
        Check(HistoricalNumericalStore.IsNativeRun(run), "Post-commit interruption lost native authority.");
        await HistoricalProductionMigration.ApplyAsync(run, plan, approval, backup, NoFault, ct);
        await RejectAsync(() =>
        {
            _ = new OrderedCommandJournal(run).ReadProjection(writable: true);
            return Task.CompletedTask;
        });
        (HistoricalNumericalStore store, VerifiedHistoricalCompletion? terminal) =
            await HistoricalNumericalStore.ReadAuthorityAsync(run, null, ct);
        Check(terminal?.Migration?.SourceHash == before.SourceHash &&
              (await File.ReadAllBytesAsync(backupMarker, ct)).AsSpan().SequenceEqual(archivedMarker),
            "Migration replaced the exact legacy identity or backup bytes.");
        DocumentStore nativeStore =
            DocumentStore.OpenHistoricalAuthorityStore(Path.Combine(run, HistoricalNumericalStore.NamespaceName), null);
        _ = await nativeStore.CollectAsync(ct);
        DeleteProjections(run);
        File.Delete(marker);
        _ = await history.ImportAsync(HistoricalNumericalStore.CatalogPath(run), false, ct: ct);
        HistoryRun after = history.Runs(10, null, null, null, null, null, ct: ct).Single();
        List<HistoryMeasurement> afterRows = history.Metrics(after.Id, null, null, null, ct: ct);
        Check(after.Id == before.Id && after.SourceHash == before.SourceHash && beforeRows.SequenceEqual(afterRows) &&
              (await store.ReadCompletionAsync(ct))?.Descriptor == terminal!.Descriptor,
            "Migration changed legacy History identity, metrics or retained authority.");
        Check(await DagFlowHistoricalReport.RenderAsync(run, ct) == 0,
            "Migrated run could not render without projections.");
        Check((await history.ImportAsync(run, false, ct: ct)).Contains("unchanged 1", StringComparison.Ordinal),
            "Repeated native import was not idempotent.");
    }

    private static void DeleteProjections(string path)
    {
        foreach (string name in new[]
                 {
                     "manifest.json", "schedule.json", "summary.json", "timings.jsonl", "counters.jsonl",
                     "commands.json"
                 })
        {
            File.Delete(Path.Combine(path, name));
        }
    }

    internal static async Task MigrateChildAsync(string run, string plan, string approval, string backup)
    {
        TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string? sought = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TEST_FAULT");
        string? marker = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TEST_MARKER");
        await HistoricalProductionMigration.ApplyAsync(run, plan, approval, backup, async point =>
        {
            if (marker is not null && sought == point)
            {
                await File.WriteAllTextAsync(marker, point);
                await hold.Task;
            }
        }, default);
    }

    private static Task InterruptMigrationAsync(string run, string plan, string approval, string backup, string point,
        CancellationToken ct)
    {
        string launcher = Environment.ProcessPath ?? throw new UnreachableException("Missing process launcher.");
        string[] args = ["--historical-migration-child", run, plan, approval, backup];
        if (string.Equals(Path.GetFileNameWithoutExtension(launcher), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            args = [Path.Combine(AppContext.BaseDirectory, "CMakeWorkflow.Profiling.Tests.dll"), .. args];
        }

        return CampaignFaultFixture.InterruptAsync(launcher, run, args, point, ct);
    }

    private static Task NoFault(string point) => Task.CompletedTask;

    private static async Task RejectAsync(Func<Task> action)
    {
        try
        {
            await action();
            throw new UnreachableException("Invalid historical consumer evidence was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new UnreachableException(message);
        }
    }
}