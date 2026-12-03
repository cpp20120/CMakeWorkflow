using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CMakeWorkflow.Binary.Capnp;

namespace CMakeWorkflow.Profiling.Historical;

internal static class HistoricalNumericalProjection
{
    private static readonly Dictionary<string, HistoricalCounterKind> Events =
        Enum.GetValues<HistoricalCounterKind>().ToDictionary(HistoricalCounter.EventName,
            StringComparer.Ordinal);

    internal static HistoricalTiming ParseTiming(string stdout, string scenario)
    {
        string line = stdout.Split('\n').FirstOrDefault(x => x.StartsWith(scenario + " ", StringComparison.Ordinal))
            ?? throw new InvalidDataException("Missing scenario timing: " + scenario);
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(line, @"([a-z0-9]+)=\s*([^\s,;]+)"))
        {
            if (!values.TryAdd(match.Groups[1].Value, match.Groups[2].Value))
            {
                throw new InvalidDataException("Duplicate historical timing field.");
            }
        }

        return scenario == "idle-burst"
            ? new(Value("p50"), Value("max"), null, Value("p99"), null)
            : new(Value("median", 1000), Value("max", 1000), Value("min", 1000), null, Value("throughput"));

        double Value(string name, double scale = 1)
        {
            return values.TryGetValue(name, out string? text) &&
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
                double.IsFinite(value * scale)
                ? value * scale : throw new InvalidDataException("Missing or invalid historical timing field: " + name);
        }
    }

    internal static IReadOnlyList<HistoricalCounter> ParseCounters(string csv)
    {
        List<HistoricalCounter> counters = [];
        HashSet<HistoricalCounterKind> seen = [];
        foreach (string line in csv.Split('\n'))
        {
            string[] fields = line.TrimEnd('\r').Split(';');
            if (fields.Length < 3)
            {
                continue;
            }

            string name = fields[2] == "page-faults:u" ? "page-faults" : fields[2];
            if (!Events.TryGetValue(name, out HistoricalCounterKind kind))
            {
                continue;
            }

            if (!seen.Add(kind) || !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture,
                    out double value) || !double.IsFinite(value))
            {
                throw new InvalidDataException("Unavailable or duplicate perf counter: " + name);
            }

            double? running = null;
            if (fields.Length > 4 && double.TryParse(fields[4].TrimEnd('%'), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double percentage))
            {
                running = double.IsFinite(percentage) ? percentage
                    : throw new InvalidDataException("Invalid perf counter running percentage: " + name);
            }
            counters.Add(new(kind, value, running));
        }
        return counters.Count == Events.Count ? counters.AsReadOnly() : throw new InvalidDataException("Incomplete perf counters.");
    }

    internal static HistoricalNumericalObservation ParseObservation(int ordinal, HistoricalScheduleEvidence schedule,
        ReadOnlySpan<byte> raw)
    {
        if (ordinal < 0 || ordinal >= schedule.Entries.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(ordinal));
        }
        HistoricalScheduleItem entry = schedule.Entries[ordinal];
        string text = Encoding.UTF8.GetString(raw);
        string digest = Convert.ToHexStringLower(SHA256.HashData(raw));
        return entry.Kind switch
        {
            "time" => new(ordinal, digest, ParseTiming(text, entry.Scenario), null),
            "stat" => new(ordinal, digest, null, ParseCounters(text)),
            _ => throw new InvalidDataException("Unsupported historical measurement kind.")
        };
    }

    internal static JsonObject TimingRow(HistoricalTiming timing) => timing.P99Us is { } p99
        ? new() { ["time_us"] = timing.TimeUs, ["p99_us"] = p99, ["max_us"] = timing.MaxUs }
        : new() { ["time_us"] = timing.TimeUs, ["min_us"] = timing.MinUs, ["max_us"] = timing.MaxUs, ["mtasks_s"] = timing.MtasksS };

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
        await foreach (HistoricalNumericalObservation observation in observations.WithCancellation(ct).ConfigureAwait(false))
        {
            TextWriter output = observation.Timing is null ? counters : timings;
            string line = Row(schedule, observation).ToJsonString() + "\n";
            await output.WriteAsync(line.AsMemory(), ct).ConfigureAwait(false);
        }
    }
}
