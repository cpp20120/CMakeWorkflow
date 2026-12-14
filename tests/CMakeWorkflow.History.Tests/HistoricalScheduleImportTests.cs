using System.Diagnostics;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using CMakeWorkflow.History.Models;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Storage.Documents;

internal static class HistoricalScheduleImportTests
{
    internal static async Task RunAsync(string root)
    {
        string run = Directory.CreateDirectory(Path.Combine(root, "typed-historical-history")).FullName;
        string manifest = Path.Combine(run, "manifest.json");
        string projection = Path.Combine(run, "schedule.json");
        string marker = Path.Combine(run, "historical-completion.json");
        HistoricalScheduleItem timing = new("time", 0, "o3", 1, "idle-burst");
        HistoricalScheduleItem counter = timing with { Kind = "stat" };
        string source = new('a', 64);
        string set = new('b', 64);
        JsonObject identity = new()
        {
            ["sourceIdentity"] = source,
            ["seed"] = 42u,
            ["algorithm"] = "python-legacy",
            ["strategy"] = "sequential",
            ["scope"] = "block"
        };
        JsonObject saved = new()
        {
            ["schemaVersion"] = 2,
            ["protocol"] = "dagflow-historical-schedule/v1",
            ["identity"] = identity,
            ["prngVersion"] = "fixture",
            ["measurementSetSha256"] = set,
            ["entries"] = new JsonArray(Entry(timing, 0), Entry(counter, 1))
        };
        await WriteAsync(projection, saved);
        string original = await CommandExecution.Sha256Async(projection, default);
        string timestamp = DateTimeOffset.UtcNow.ToString("O");
        await WriteAsync(manifest, new()
        {
            ["started_utc"] = timestamp,
            ["finished_utc"] = timestamp,
            ["schedule_sha256"] = original,
            ["native_command_journal_version"] = 1,
            ["scheduling"] = new JsonObject { ["identity"] = identity.DeepClone() }
        });

        JsonObject time = Row(timing, 0);
        time["time_us"] = 0.12345678901234567;
        JsonObject stat = Row(counter, 1);
        stat["counts"] = new JsonObject { ["cycles:u"] = 0d };
        await WriteAsync(Path.Combine(run, "timings.jsonl"), time);
        await WriteAsync(Path.Combine(run, "counters.jsonl"), stat);
        await WriteAsync(Path.Combine(run, "summary.json"), []);
        OrderedCommandJournal journal = new(run);
        journal.Initialize();
        journal.BindSchedule(original);
        int sequence = 0;
        foreach (HistoricalScheduleItem entry in new[] { timing, counter })
        {
            OrderedCommandJournal.Intent intent = OrderedCommandJournal.Prepare(entry.Label, "fixture", [], run, 300,
                null, new Dictionary<string, string>(), false);
            journal.Append(intent, sequence++);
            journal.Complete(intent, new(0, false, 1), sequence);
        }

        JsonObject hashes = [];
        foreach (string name in new[]
                     { "manifest.json", "schedule.json", "timings.jsonl", "counters.jsonl", "summary.json" })
        {
            hashes[name] = await CommandExecution.Sha256Async(Path.Combine(run, name), default);
        }

        await WriteAsync(marker, new()
        {
            ["schemaVersion"] = 2,
            ["status"] = "succeeded",
            ["sha256"] = hashes,
            ["commands_native_sha256"] = OrderedCommandJournal.Hash(journal.ReadProjection().ToJsonString())
        });
        using HistoryStore history = new(Path.Combine(root, "typed-historical.sqlite"));
        _ = await history.ImportAsync(run, false);
        HistoryRun originalRun = history.Runs(1, null, null, null, null, null).Single();
        List<HistoryMeasurement> before = history.Metrics(originalRun.Id, null, null, null);

        HistoricalScheduleEvidence typed = new(original, source, "python-legacy", "fixture", 42, "sequential", "block",
            set,
            "0-1", 1, 1, 1, 300, [timing, counter]);
        OrderedCommandJournal.HistoricalScheduleReference binding =
            (await HistoricalScheduleDocuments.PublishAsync(run, typed, default)) with { Approval = new('c', 64) };
        journal.BindHistoricalSchedule(binding, original);
        File.Delete(projection);
        _ = await history.ImportAsync(run, false);
        HistoryRun migratedRun = history.Runs(1, null, null, null, null, null).Single();
        List<HistoryMeasurement> after = history.Metrics(migratedRun.Id, null, null, null);
        Check(originalRun.Id == migratedRun.Id, "Native schedule import changed History run identity.");
        Check(originalRun.SourceHash == migratedRun.SourceHash,
            "Native schedule import changed the historical source hash.");
        Check(before.Count == 2 && before.SequenceEqual(after) &&
              after.Any(value => value.Unit == "count" && value.Value == 0) &&
              after.Any(value => value.Unit == "us" && value.Value == 0.12345678901234567),
            "Native schedule import changed measurement precision, units or absence semantics.");

        string blob = HistoricalScheduleDocuments.BlobPath(run, binding.Blob);
        await File.AppendAllTextAsync(blob, " ");
        try
        {
            _ = await history.ImportAsync(run, false);
            throw new UnreachableException("History accepted corrupted retained scheduling evidence.");
        }
        catch (InvalidDataException)
        {
        }

        Check(history.Metrics(migratedRun.Id, null, null, null).SequenceEqual(after),
            "A rejected retained schedule modified indexed measurements.");
        Console.WriteLine(
            "History preserved placement, precision, units and identity after historical schedule migration.");

        static JsonObject Entry(HistoricalScheduleItem item, int order) => new()
        {
            ["kind"] = item.Kind,
            ["trial"] = item.Trial,
            ["profile"] = item.Profile,
            ["workers"] = item.Workers,
            ["scenario"] = item.Scenario,
            ["label"] = item.Label,
            ["block"] = item.Block,
            ["pair"] = item.Pair,
            ["order"] = order
        };

        JsonObject Row(HistoricalScheduleItem item, int order) => new()
        {
            ["profile"] = item.Profile,
            ["workers"] = item.Workers,
            ["scenario"] = item.Scenario,
            ["trial"] = item.Trial,
            ["schedule_order"] = order,
            ["block_id"] = item.Block,
            ["pair_id"] = item.Pair,
            ["seed"] = 42,
            ["prng"] = "python-legacy",
            ["prng_version"] = "fixture",
            ["schedule_strategy"] = "sequential",
            ["shuffle_scope"] = "block",
            ["measurement_set_sha256"] = set
        };
    }

    private static Task WriteAsync(string path, JsonObject value) =>
        File.WriteAllTextAsync(path, value.ToJsonString() + "\n");

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new UnreachableException(message);
        }
    }
}