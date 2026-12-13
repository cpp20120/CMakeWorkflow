using System.Globalization;
using Capnp.Managed;
using Wire = Capnp.Generated.HistoricalSchedule;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>One ordinal in the retained historical capture workload.</summary>
public sealed record HistoricalScheduleItem(string Kind, int Trial, string Profile, int Workers, string Scenario)
{
    public string Label =>
        string.Create(CultureInfo.InvariantCulture, $"{Kind}-{Trial}-{Profile}-{Workers}-{Scenario}");

    public string Block => string.Create(CultureInfo.InvariantCulture, $"{Kind}-{Trial}");
    public string Pair => string.Create(CultureInfo.InvariantCulture, $"{Block}-{Workers}-{Scenario}");
}

/// <summary>Immutable historical capture order and the conditions that identify the experiment.</summary>
public sealed record HistoricalScheduleEvidence(
    string PublicSha256,
    string SourceIdentity,
    string Algorithm,
    string PrngVersion,
    uint Seed,
    string Strategy,
    string Scope,
    string MeasurementSetSha256,
    string CpuSet,
    int Jobs,
    int TimingTrials,
    int StatTrials,
    int TimeoutSeconds,
    IReadOnlyList<HistoricalScheduleItem> Entries)
{
    private static readonly MessageLimits Limits = CapnpWire.ViewLimits with { MaxListElements = 64_000 };

    public byte[] Encode()
    {
        if (!Digest(PublicSha256) || !Digest(SourceIdentity) || !Digest(MeasurementSetSha256) ||
            string.IsNullOrWhiteSpace(Algorithm) || string.IsNullOrWhiteSpace(PrngVersion) ||
            string.IsNullOrWhiteSpace(Strategy) || Scope is not ("global" or "block") ||
            string.IsNullOrWhiteSpace(CpuSet) ||
            Jobs < 1 || TimingTrials is < 1 or > 1000 || StatTrials is < 1 or > 1000 || TimeoutSeconds < 1 ||
            Entries.Count is < 1 or > 48_000)
        {
            throw new InvalidDataException("Invalid historical schedule identity.");
        }

        MessageBuilder message = new(Limits);
        Wire.Schedule.Builder root = Wire.Schedule.InitRoot(message);
        root.SetVersion(1);
        root.SetPublicSha256(PublicSha256);
        root.SetSourceIdentity(SourceIdentity);
        root.SetAlgorithm(Algorithm);
        root.SetPrngVersion(PrngVersion);
        root.SetSeed(Seed);
        root.SetStrategy(Strategy);
        root.SetScope(Scope);
        root.SetMeasurementSetSha256(MeasurementSetSha256);
        root.SetCpuSet(CpuSet);
        root.SetJobs(Jobs);
        root.SetTimingTrials(TimingTrials);
        root.SetStatTrials(StatTrials);
        root.SetTimeoutSeconds(TimeoutSeconds);
        Wire.Schedule.EntriesListBuilder entries = root.InitEntries(Entries.Count);
        HashSet<HistoricalScheduleItem> unique = [];
        for (int i = 0; i < Entries.Count; i++)
        {
            HistoricalScheduleItem item = Entries[i];
            if (item.Kind is not ("time" or "stat") || item.Trial < 0 ||
                item.Trial >= (item.Kind == "time" ? TimingTrials : StatTrials) ||
                string.IsNullOrWhiteSpace(item.Profile) || item.Workers < 1 ||
                string.IsNullOrWhiteSpace(item.Scenario) || !unique.Add(item))
            {
                throw new InvalidDataException("Invalid or duplicate historical measurement ordinal.");
            }

            Wire.Measurement.Builder row = entries[i];
            row.SetKind(item.Kind);
            row.SetTrial(item.Trial);
            row.SetProfile(item.Profile);
            row.SetWorkers(item.Workers);
            row.SetScenario(item.Scenario);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    public static HistoricalScheduleEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Schedule.Reader root = Wire.Schedule.ReadRoot(FrameCodec.Read(frame, Limits));
        if (root.Version != 1 || root.Entries.Count is < 1 or > 48_000)
        {
            throw new InvalidDataException("Unsupported native historical schedule.");
        }

        List<HistoricalScheduleItem> entries = new(root.Entries.Count);
        foreach (Wire.Measurement.Reader row in root.Entries)
        {
            entries.Add(new(row.DecodeKind() ?? "", row.Trial, row.DecodeProfile() ?? "", row.Workers,
                row.DecodeScenario() ?? ""));
        }

        HistoricalScheduleEvidence schedule = new(root.DecodePublicSha256() ?? "", root.DecodeSourceIdentity() ?? "",
            root.DecodeAlgorithm() ?? "", root.DecodePrngVersion() ?? "", root.Seed, root.DecodeStrategy() ?? "",
            root.DecodeScope() ?? "", root.DecodeMeasurementSetSha256() ?? "", root.DecodeCpuSet() ?? "",
            root.Jobs, root.TimingTrials, root.StatTrials, root.TimeoutSeconds, entries.AsReadOnly());
        return frame.SequenceEqual(schedule.Encode())
            ? schedule
            : throw new InvalidDataException("Noncanonical historical schedule.");
    }

    private static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
}