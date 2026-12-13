using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Profiling.Historical;

internal enum HistoricalCaptureBoundary
{
    MeasurementIntentCommitted,
    OutcomeCommitted,
    MeasurementsPublished,
    MeasurementsSealed
}

public static partial class DagFlowHistoricalCapture
{
    internal static HistoricalAdmissionEvidence Admission(HistoricalNumericalStore store, JsonObject manifest,
        JsonObject sourceHashes, string sourceIdentity) =>
        new(store.ScheduleReferenceIdentity, store.Schedule.PublicSha256, store.Schedule.MeasurementSetSha256,
            sourceIdentity,
            [.. sourceHashes.Select(file => new HistoricalFileDigest(file.Key, file.Value!.GetValue<string>()))],
            DateTimeOffset.Parse(Field(manifest, "started_utc"), CultureInfo.InvariantCulture).UtcTicks,
            Field(manifest, "source"), Field(manifest, "build"), Field(manifest, "allocator"),
            manifest["pin_threads"]!.GetValue<bool>(), manifest["frequency_locked"]!.GetValue<bool>(), Events,
            Field(manifest, "record_event"), Field(manifest, "call_graph"), Field(manifest, "ordering"));

    private static async Task VerifyPublishedPrefixAsync(HistoricalNumericalStore store,
        WorkflowCommandDispatcher.Historical dispatcher, CancellationToken ct)
    {
        using IEnumerator<OrderedCommandJournal.Entry> commands = dispatcher.SavedMeasurements.GetEnumerator();
        int ordinal = 0;
        await foreach (HistoricalNumericalObservation observation in store.ReadAsync(ct))
        {
            HistoricalScheduleItem expected = store.Schedule.Entries[ordinal];
            if (observation.Ordinal != ordinal++ || !commands.MoveNext() ||
                commands.Current.Intent.Label != expected.Label ||
                observation.RawSha256 != (expected.Kind == "time"
                    ? commands.Current.Outcome!.StdoutSha256
                    : commands.Current.Outcome!.OutputSha256))
            {
                throw new InvalidDataException(
                    "The published historical measurement prefix differs from the committed journal. Preserve the run for reconciliation.");
            }
        }
    }

    private static async Task PublishMeasurementsAsync(HistoricalNumericalStore store,
        WorkflowCommandDispatcher.Historical dispatcher,
        string output, Func<string, int, string, string[]> invocation, JsonObject binaries,
        Action<HistoricalCaptureBoundary>? fault, CancellationToken ct)
    {
        List<HistoricalNumericalObservation> pending = new(HistoricalNumericalBatch.MaxObservations);
        await using IAsyncEnumerator<HistoricalNumericalObservation> saved = store.ReadAsync(ct).GetAsyncEnumerator(ct);
        bool hasSaved = await saved.MoveNextAsync();
        HistoricalScheduleEvidence schedule = store.Schedule;
        for (int ordinal = 0; ordinal < schedule.Entries.Count; ordinal++)
        {
            HistoricalScheduleItem item = schedule.Entries[ordinal];
            if (hasSaved && saved.Current.Ordinal != ordinal)
            {
                throw new InvalidDataException(
                    "Published historical observations are missing an ordinal in the committed prefix.");
            }

            string[] args = invocation(item.Profile, item.Workers, item.Scenario);
            string? csv = item.Kind == "stat" ? Path.Combine(output, item.Label + ".csv") : null;
            string[] argv = csv is null
                ? args
                : ["stat", "-x", ";", "-o", csv, "-e", string.Join(",", Events), "--", "taskset", .. args];
            string binary = Field(binaries[item.Profile]!.AsObject(), "sha256");
            OrderedCommandJournal.Entry command = await dispatcher.RunAsync(item.Label,
                csv is null ? "taskset" : "perf",
                argv, csv, schedule.TimeoutSeconds, binary, allowDispatch: !hasSaved, ct);
            fault?.Invoke(HistoricalCaptureBoundary.OutcomeCommitted);
            HistoricalNumericalObservation observation =
                await dispatcher.ReadObservationAsync(command, schedule, ordinal, ct);
            if (hasSaved)
            {
                if (!HistoricalRawNumericalEvidence.Matches(saved.Current, observation))
                {
                    throw new InvalidDataException(
                        "Committed historical batch differs from the reopened command outcome.");
                }

                hasSaved = await saved.MoveNextAsync();
            }
            else
            {
                pending.Add(observation);
                if (pending.Count == HistoricalNumericalBatch.MaxObservations || ordinal == schedule.Entries.Count - 1)
                {
                    _ = await store.AppendAsync(pending, ct);
                    pending.Clear();
                    fault?.Invoke(HistoricalCaptureBoundary.MeasurementsPublished);
                }
            }
        }

        if (hasSaved)
        {
            throw new InvalidDataException("Historical measurements extend past the admitted schedule.");
        }
    }

    private static async Task<(List<JsonObject> Timings, List<JsonObject> Counters)> ReadMeasurementsAsync(
        HistoricalNumericalStore store, CancellationToken ct)
    {
        List<JsonObject> timings = [];
        List<JsonObject> counters = [];
        int ordinal = 0;
        await foreach (HistoricalNumericalObservation observation in store.ReadAsync(ct))
        {
            if (observation.Ordinal != ordinal++)
            {
                throw new InvalidDataException("Historical measurement coverage is incomplete.");
            }

            (observation.Timing is null ? counters : timings).Add(
                HistoricalNumericalProjection.Row(store.Schedule, observation));
        }

        return ordinal == store.Schedule.Entries.Count
            ? (timings, counters)
            : throw new InvalidDataException("Historical measurement coverage is incomplete.");
    }

    internal static HistoricalResultEvidence CaptureResult(string output, JsonObject manifest,
        IReadOnlyList<HistoricalSamplingPeriod> periods, DocumentDescriptor admission, DocumentDescriptor seal)
    {
        JsonObject fp = manifest["diagnostic_frame_pointers"]!.AsObject();
        List<HistoricalExecutable> executables = [];
        AddExecutables(manifest["binaries"]!.AsObject(), false);
        AddExecutables(fp["binaries"]!.AsObject(), true);
        return new(new(admission.Id.Value, admission.Blob.Value), new(seal.Id.Value, seal.Blob.Value),
            Field(manifest, "cpu"),
            Field(manifest, "compiler"), Field(manifest, "perf"), executables, Field(manifest, "sampling"), periods,
            new(Field(fp, "flags"), Field(fp, "call_graph"), Field(fp, "purpose")));

        void AddExecutables(JsonObject binaries, bool framePointers)
        {
            foreach ((string profile, JsonNode? value) in binaries)
            {
                JsonObject binary = value!.AsObject();
                string path = Path.GetRelativePath(output, Field(binary, "path")).Replace('\\', '/');
                executables.Add(new(profile, framePointers, new(path, Field(binary, "sha256"))));
            }
        }
    }

    // Compatibility projections for the existing renderer. They are emitted
    // only after verified native completion, which never reads them.
    internal static async Task<JsonArray> ExportNativeAsync(string output, HistoricalNumericalStore store,
        VerifiedHistoricalCompletion terminal, IReadOnlyList<OrderedCommandJournal.Entry> commands,
        Action<string>? guard, CancellationToken ct)
    {
        HistoricalAdmissionEvidence admission = terminal.Admission;
        HistoricalResultEvidence result = terminal.Result;
        long finishedUtcTicks = terminal.Completion.FinishedUtcTicks;
        HistoricalScheduleEvidence schedule = store.Schedule;

        DagFlowHistoricalOptions options = new(output, output, schedule.TimingTrials, schedule.StatTrials,
            schedule.Jobs,
            ShuffleAlgorithm: schedule.Algorithm, Seeds: [schedule.Seed], ScheduleStrategy: schedule.Strategy,
            ShuffleScope: schedule.Scope);

        string Projection(string name)
        {
            string path = Path.Combine(output, name);
            guard?.Invoke(path);
            ArtifactStoreFiles.RequireUnredirected(path);
            return path;
        }

        JsonObject binaries = [];
        JsonObject fpBinaries = [];
        foreach (HistoricalExecutable binary in result.Executables)
        {
            (binary.FramePointers ? fpBinaries : binaries)[binary.Profile] = new JsonObject
            {
                ["path"] = Path.Combine(output, binary.File.Path.Replace('/', Path.DirectorySeparatorChar)),
                ["sha256"] = binary.File.Sha256
            };
        }

        JsonObject hashes = [];
        foreach (HistoricalFileDigest file in admission.SourceFiles)
        {
            hashes[file.Path] = file.Sha256;
        }

        JsonObject periods = [];
        foreach (HistoricalSamplingPeriod period in result.Periods.Where(period => !period.FramePointers))
        {
            periods[period.Label] = period.Period;
        }

        JsonObject manifest = new()
        {
            ["native_command_journal_version"] = 2,
            ["native_schedule_version"] = 1,
            ["started_utc"] = Instant(admission.StartedUtcTicks),
            ["finished_utc"] = Instant(finishedUtcTicks),
            ["source"] = admission.SourceDescription,
            ["source_sha256"] = hashes,
            ["cpus"] = schedule.CpuSet,
            ["pin_threads"] = admission.PinThreads,
            ["allocator"] = admission.Allocator,
            ["timing_trials"] = schedule.TimingTrials,
            ["stat_trials"] = schedule.StatTrials,
            ["jobs"] = schedule.Jobs,
            ["events"] = new JsonArray([.. admission.CounterEvents.Select(item => (JsonNode?)JsonValue.Create(item))]),
            ["record_event"] = admission.RecordEvent,
            ["call_graph"] = admission.CallGraph,
            ["frequency_locked"] = admission.FrequencyLocked,
            ["build"] = admission.BuildDescription,
            ["ordering"] = admission.Ordering,
            ["schedule_sha256"] = schedule.PublicSha256,
            ["schedule_file"] = "schedule.json",
            ["scheduling"] = HistoricalSchedule.ProjectScheduling(schedule, options),
            ["binaries"] = binaries,
            ["cpu"] = result.Cpu,
            ["compiler"] = result.Compiler,
            ["perf"] = result.Perf,
            ["sampling"] = result.SamplingDescription,
            ["profile_periods"] = periods
        };
        if (result.FramePointers is { } fp)
        {
            manifest["diagnostic_frame_pointers"] = new JsonObject
            {
                ["flags"] = fp.Flags,
                ["call_graph"] = fp.CallGraph,
                ["cpus"] = schedule.CpuSet,
                ["purpose"] = fp.Purpose,
                ["binaries"] = fpBinaries
            };
        }

        (List<JsonObject> timings, List<JsonObject> counters) = await ReadMeasurementsAsync(store, ct);
        JsonArray summary = Summarize(timings, counters);
        await WriteLines(Projection("timings.jsonl"), timings, ct);
        await WriteLines(Projection("counters.jsonl"), counters, ct);
        await WriteCsv(Projection("summary.csv"), summary, ct);
        await DurableByteWriter.WriteAsync(Projection("summary.json"),
            Encoding.UTF8.GetBytes(summary.ToJsonString() + "\n"), ct);
        await HistoricalSchedule.SaveAsync(Projection("schedule.json"),
            HistoricalSchedule.ProjectNativeSchedule(schedule, options), ct);
        await DurableByteWriter.WriteAsync(Projection("manifest.json"),
            Encoding.UTF8.GetBytes(manifest.ToJsonString() + "\n"), ct);
        OrderedCommandJournal journal = new(output, historicalAuthority: true);
        _ = Projection("commands.json");
        await journal.WriteProjectionAsync(new JsonArray([.. commands.Select(entry => (JsonNode?)entry.Project())]));
        return summary;
    }

    private static string Field(JsonObject value, string name) =>
        value[name]?.GetValue<string>() ?? throw new InvalidDataException("Missing historical capture field: " + name);

    private static string Instant(long ticks) =>
        new DateTimeOffset(ticks, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);
}