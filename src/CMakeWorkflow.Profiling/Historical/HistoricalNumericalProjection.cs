using System.Text.Json.Nodes;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Binary.Capnp;

namespace CMakeWorkflow.Profiling.Historical;

internal static class HistoricalNumericalProjection
{
    internal static HistoricalTiming ParseTiming(string stdout, string scenario) =>
        HistoricalRawNumericalEvidence.ParseTiming(stdout, scenario);

    internal static IReadOnlyList<HistoricalCounter> ParseCounters(string csv) =>
        HistoricalRawNumericalEvidence.ParseCounters(csv);

    internal static HistoricalNumericalObservation ParseObservation(int ordinal, HistoricalScheduleEvidence schedule,
        ReadOnlySpan<byte> raw) => HistoricalRawNumericalEvidence.ParseObservation(ordinal, schedule, raw);

    internal static JsonObject TimingRow(HistoricalTiming timing) => timing.P99Us is { } p99
        ? new() { ["time_us"] = timing.TimeUs, ["p99_us"] = p99, ["max_us"] = timing.MaxUs }
        : new()
        {
            ["time_us"] = timing.TimeUs,
            ["min_us"] = timing.MinUs,
            ["max_us"] = timing.MaxUs,
            ["mtasks_s"] = timing.MtasksS
        };

    internal static (JsonObject Counts, JsonObject Running) CounterFields(IReadOnlyList<HistoricalCounter> counters)
    {
        JsonObject counts = [];
        JsonObject running = [];
        foreach (HistoricalCounter counter in counters)
        {
            counts[HistoricalCounter.EventName(counter.Kind)] = counter.Value;
            if (counter.RunningPct is { } percentage)
            {
                running[HistoricalCounter.EventName(counter.Kind)] = percentage;
            }
        }

        return (counts, running);
    }

    internal static JsonObject Row(HistoricalScheduleEvidence schedule, HistoricalNumericalObservation observation)
    {
        observation.ValidateAgainst(schedule);
        JsonObject row;
        if (observation.Timing is { } timing)
        {
            row = TimingRow(timing);
        }
        else
        {
            (JsonObject counts, JsonObject running) = CounterFields(observation.Counters!);
            row = new() { ["counts"] = counts, ["running_pct"] = running };
        }

        AddPlacement(row, schedule, observation.Ordinal);
        return row;
    }

    internal static void AddPlacement(JsonObject row, HistoricalScheduleEvidence schedule, int ordinal)
    {
        HistoricalScheduleItem entry = schedule.Entries[ordinal];
        row["profile"] = entry.Profile;
        row["workers"] = entry.Workers;
        row["scenario"] = entry.Scenario;
        row["trial"] = entry.Trial;
        row["schedule_order"] = ordinal;
        row["block_id"] = entry.Block;
        row["pair_id"] = entry.Pair;
        row["seed"] = schedule.Seed;
        row["prng"] = schedule.Algorithm;
        row["prng_version"] = schedule.PrngVersion;
        row["schedule_strategy"] = schedule.Strategy;
        row["shuffle_scope"] = schedule.Scope;
        row["measurement_set_sha256"] = schedule.MeasurementSetSha256;
    }

    internal static async Task WriteJsonLinesAsync(HistoricalScheduleEvidence schedule,
        IAsyncEnumerable<HistoricalNumericalObservation> observations, TextWriter timings, TextWriter counters,
        CancellationToken ct)
    {
        await foreach (HistoricalNumericalObservation observation in observations.WithCancellation(ct)
                           .ConfigureAwait(false))
        {
            TextWriter output = observation.Timing is null ? counters : timings;
            string line = Row(schedule, observation).ToJsonString() + "\n";
            await output.WriteAsync(line.AsMemory(), ct).ConfigureAwait(false);
        }
    }
}