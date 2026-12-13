using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CMakeWorkflow.Binary.Capnp;

namespace CMakeWorkflow.CMake.Execution;

internal static class HistoricalRawNumericalEvidence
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
                ? value * scale
                : throw new InvalidDataException("Missing or invalid historical timing field: " + name);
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
                running = double.IsFinite(percentage)
                    ? percentage
                    : throw new InvalidDataException("Invalid perf counter running percentage: " + name);
            }

            counters.Add(new(kind, value, running));
        }

        return counters.Count == Events.Count
            ? counters.AsReadOnly()
            : throw new InvalidDataException("Incomplete perf counters.");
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

    internal static bool Matches(HistoricalNumericalObservation actual, HistoricalNumericalObservation expected) =>
        actual.RawSha256 == expected.RawSha256 && actual.Ordinal == expected.Ordinal && SameValues(actual, expected);

    private static bool SameValues(HistoricalNumericalObservation actual, HistoricalNumericalObservation expected) =>
        actual.Timing is { } timing && expected.Timing is { } reference
            ? Equal(timing.TimeUs, reference.TimeUs) && Equal(timing.MaxUs, reference.MaxUs) &&
              Equal(timing.MinUs, reference.MinUs) && Equal(timing.P99Us, reference.P99Us) &&
              Equal(timing.MtasksS, reference.MtasksS)
            : actual.Counters is { } counters && expected.Counters is { } expectedCounters &&
              counters.SequenceEqual(expectedCounters.OrderBy(counter => counter.Kind), CounterBits.Instance);

    private static bool Equal(double? left, double? right) => left.HasValue == right.HasValue &&
                                                              BitConverter.DoubleToInt64Bits(
                                                                  left.GetValueOrDefault()) ==
                                                              BitConverter.DoubleToInt64Bits(right.GetValueOrDefault());

    private sealed class CounterBits : IEqualityComparer<HistoricalCounter>
    {
        internal static CounterBits Instance { get; } = new();

        public bool Equals(HistoricalCounter? x, HistoricalCounter? y) => x is not null && y is not null &&
                                                                          x.Kind == y.Kind && Equal(x.Value, y.Value) &&
                                                                          Equal(x.RunningPct, y.RunningPct);

        public int GetHashCode(HistoricalCounter obj) =>
            HashCode.Combine(obj.Kind, obj.Value, obj.RunningPct);
    }
}