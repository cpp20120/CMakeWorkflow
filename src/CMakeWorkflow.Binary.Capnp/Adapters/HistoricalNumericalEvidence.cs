using Capnp.Managed;
using Wire = Capnp.Generated.HistoricalNumerical;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>Timing values in microseconds and optional throughput in million tasks per second.</summary>
public sealed record HistoricalTiming(double TimeUs, double MaxUs, double? MinUs, double? P99Us, double? MtasksS)
{
    internal int Presence => (MinUs.HasValue ? 1 : 0) | (P99Us.HasValue ? 2 : 0) | (MtasksS.HasValue ? 4 : 0);

    internal bool IsValid => Presence is 2 or 5 && double.IsFinite(TimeUs) && double.IsFinite(MaxUs) &&
                             double.IsFinite(MinUs ?? 0) && double.IsFinite(P99Us ?? 0) &&
                             double.IsFinite(MtasksS ?? 0);
}

/// <summary>Fixed perf event identities in canonical storage order.</summary>
public enum HistoricalCounterKind
{
    Cycles,
    Instructions,
    Branches,
    BranchMisses,
    CacheReferences,
    CacheMisses,
    PageFaults
}

/// <summary>Perf's reported, possibly scaled count, and optional running percentage.</summary>
public sealed record HistoricalCounter(HistoricalCounterKind Kind, double Value, double? RunningPct)
{
    public static string EventName(HistoricalCounterKind kind) => kind switch
    {
        HistoricalCounterKind.Cycles => "cycles:u",
        HistoricalCounterKind.Instructions => "instructions:u",
        HistoricalCounterKind.Branches => "branches:u",
        HistoricalCounterKind.BranchMisses => "branch-misses:u",
        HistoricalCounterKind.CacheReferences => "cache-references:u",
        HistoricalCounterKind.CacheMisses => "cache-misses:u",
        HistoricalCounterKind.PageFaults => "page-faults",
        _ => throw new InvalidDataException("Unknown historical perf event.")
    };
}

/// <summary>One ordinal and the SHA-256 of its raw stdout or perf CSV observation.</summary>
public sealed record HistoricalNumericalObservation(
    int Ordinal,
    string RawSha256,
    HistoricalTiming? Timing,
    IReadOnlyList<HistoricalCounter>? Counters)
{
    /// <summary>Checks measurement kind and timing shape against the admitted ordinal.</summary>
    public void ValidateAgainst(HistoricalScheduleEvidence schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (Ordinal < 0 || Ordinal >= schedule.Entries.Count)
        {
            throw new InvalidDataException("Historical numerical ordinal is outside the schedule.");
        }

        HistoricalScheduleItem entry = schedule.Entries[Ordinal];
        if (Timing is null
                ? entry.Kind != "stat"
                : entry.Kind != "time" || Timing.P99Us.HasValue != (entry.Scenario == "idle-burst"))
        {
            throw new InvalidDataException(
                "Historical numerical observation differs from its scheduled kind or timing shape.");
        }
    }
}

/// <summary>Canonical bounded batch bound to one retained schedule document and its framed blob.</summary>
public sealed record HistoricalNumericalBatch(
    string ScheduleDocument,
    string ScheduleBlob,
    IReadOnlyList<HistoricalNumericalObservation> Observations)
{
    public const int MaxObservations = 128;
    private const int CounterCount = 7;

    public byte[] Encode()
    {
        if (!Digest(ScheduleDocument) || !Digest(ScheduleBlob) || Observations.Count is < 1 or > MaxObservations)
        {
            throw new InvalidDataException("Invalid historical numerical batch identity or length.");
        }

        MessageBuilder message = new(CapnpWire.ViewLimits);
        Wire.Batch.Builder root = Wire.Batch.InitRoot(message);
        root.SetVersion(1);
        root.SetScheduleDocument(ScheduleDocument);
        root.SetScheduleBlob(ScheduleBlob);
        Wire.Batch.ObservationsListBuilder list = root.InitObservations(Observations.Count);
        int previous = -1;
        for (int i = 0; i < Observations.Count; i++)
        {
            HistoricalNumericalObservation observation = Observations[i];
            if (observation.Ordinal <= previous || observation.Ordinal >= 48_000 || !Digest(observation.RawSha256) ||
                (observation.Timing is null) == (observation.Counters is null))
            {
                throw new InvalidDataException("Invalid or unordered historical numerical observation.");
            }

            previous = observation.Ordinal;
            Wire.Observation.Builder row = list[i];
            row.SetOrdinal((uint)observation.Ordinal);
            row.SetRawSha256(observation.RawSha256);
            if (observation.Timing is { IsValid: true } timing)
            {
                Wire.Timing.Builder value = row.InitTiming();
                value.SetTimeUs(timing.TimeUs);
                value.SetMaxUs(timing.MaxUs);
                value.SetMinUs(timing.MinUs ?? 0);
                value.SetP99Us(timing.P99Us ?? 0);
                value.SetMtasksS(timing.MtasksS ?? 0);
                value.SetPresent((byte)timing.Presence);
            }
            else if (observation.Counters is { Count: CounterCount } counters)
            {
                WriteCounters(row.InitCounters(CounterCount), counters);
            }
            else
            {
                throw new InvalidDataException("Invalid timing shape or incomplete historical counter set.");
            }
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    private static void WriteCounters(Wire.Observation.CountersListBuilder list,
        IReadOnlyList<HistoricalCounter> counters)
    {
        HistoricalCounter[] sorted = [.. counters.OrderBy(counter => counter.Kind)];
        for (int i = 0; i < sorted.Length; i++)
        {
            HistoricalCounter counter = sorted[i];
            if ((int)counter.Kind != i || !double.IsFinite(counter.Value) || !double.IsFinite(counter.RunningPct ?? 0))
            {
                throw new InvalidDataException("Invalid or duplicate historical perf counter.");
            }

            Wire.Counter.Builder row = list[i];
            row.SetKind((Wire.CounterKind)i);
            row.SetValue(counter.Value);
            row.SetHasRunningPct(counter.RunningPct.HasValue);
            row.SetRunningPct(counter.RunningPct ?? 0);
        }
    }

    public static HistoricalNumericalBatch Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Batch.Reader root = Wire.Batch.ReadRoot(FrameCodec.Read(frame, CapnpWire.ViewLimits));
        if (root.Version != 1 || root.Observations.Count is < 1 or > MaxObservations)
        {
            throw new InvalidDataException("Unsupported historical numerical batch.");
        }

        List<HistoricalNumericalObservation> observations = new(root.Observations.Count);
        foreach (Wire.Observation.Reader row in root.Observations)
        {
            int ordinal = row.Ordinal < 48_000
                ? (int)row.Ordinal
                : throw new InvalidDataException("Invalid historical ordinal.");
            string raw = row.DecodeRawSha256() ?? "";
            switch (row.Which)
            {
                case Wire.Observation.Variant.Timing:
                    Wire.Timing.Reader timing = row.Timing;
                    observations.Add(new(ordinal, raw, new(timing.TimeUs, timing.MaxUs,
                        Optional(timing.Present, 1, timing.MinUs), Optional(timing.Present, 2, timing.P99Us),
                        Optional(timing.Present, 4, timing.MtasksS)), null));
                    break;
                case Wire.Observation.Variant.Counters:
                    if (row.Counters.Count != CounterCount)
                    {
                        throw new InvalidDataException("Incomplete historical counter set.");
                    }

                    List<HistoricalCounter> counters = new(CounterCount);
                    foreach (Wire.Counter.Reader counter in row.Counters)
                    {
                        counters.Add(new((HistoricalCounterKind)counter.Kind, counter.Value,
                            counter.HasRunningPct ? counter.RunningPct : null));
                    }

                    observations.Add(new(ordinal, raw, null, counters.AsReadOnly()));
                    break;
                default:
                    throw new InvalidDataException("Invalid historical numerical union.");
            }
        }

        HistoricalNumericalBatch batch = new(root.DecodeScheduleDocument() ?? "", root.DecodeScheduleBlob() ?? "",
            observations.AsReadOnly());
        return frame.SequenceEqual(batch.Encode())
            ? batch
            : throw new InvalidDataException("Noncanonical historical numerical batch.");
    }

    private static double? Optional(int mask, int flag, double value) => (mask & flag) != 0 ? value : null;

    private static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
}