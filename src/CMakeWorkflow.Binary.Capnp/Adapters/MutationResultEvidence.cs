using System.Globalization;
using Capnp.Managed;
using Wire = Capnp.Generated.MutationEvidence;

namespace CMakeWorkflow.Binary.Capnp;

public sealed record MutationBaselineEvidence(string Name, string Status, string Output);

public sealed record MutationObservationEvidence(
    string Name,
    string Model,
    string Source,
    string Status,
    double Seconds,
    string Output);

/// <summary>Ordered, typed protocol-mutation observations, bound to admission and the original report identity.</summary>
public sealed record MutationResultEvidence(
    string TrialJournal,
    string DefinitionDocumentId,
    string Status,
    string ReportSha256,
    IReadOnlyList<MutationBaselineEvidence> Baseline,
    IReadOnlyList<MutationObservationEvidence> Mutants)
{
    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool IsOutcome(string status) =>
        status is "TIMEOUT" or "SURVIVED" or "KILLED(schedule)" or "KILLED(property)" ||
        (status.StartsWith("CRASH(exit=", StringComparison.Ordinal) && status.EndsWith(')') &&
         int.TryParse(status.AsSpan(11, status.Length - 12), NumberStyles.AllowLeadingSign,
             CultureInfo.InvariantCulture, out _));

    private void Validate()
    {
        if (!Guid.TryParseExact(TrialJournal, "N", out Guid id) || id == Guid.Empty ||
            id.ToString("N") != TrialJournal ||
            !IsDigest(DefinitionDocumentId) || !IsDigest(ReportSha256) ||
            Status is not ("succeeded" or "failed" or "canceled") ||
            Baseline.Count is < 1 or > CapnpWire.MaxCollection || Mutants.Count > CapnpWire.MaxCollection)
        {
            throw new InvalidDataException("Invalid protocol mutation result.");
        }

        HashSet<string> models = new(StringComparer.Ordinal);
        bool failedBaseline = false;
        foreach (MutationBaselineEvidence entry in Baseline)
        {
            bool buildFailure = entry.Status == "BUILD_ERROR" && entry.Name is { Length: > 6 } name &&
                                name.StartsWith("build/", StringComparison.Ordinal) && Status == "failed";
            if (string.IsNullOrWhiteSpace(entry.Name) || !models.Add(entry.Name) || failedBaseline ||
                entry.Output is null || (entry.Status != "PASS" && !buildFailure && !IsOutcome(entry.Status)) ||
                entry.Status == "SURVIVED")
            {
                throw new InvalidDataException("Invalid protocol mutation baseline.");
            }

            failedBaseline = entry.Status != "PASS";
        }

        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (MutationObservationEvidence entry in Mutants)
        {
            if (failedBaseline || string.IsNullOrWhiteSpace(entry.Name) || !names.Add(entry.Name) ||
                !models.Contains(entry.Model) || string.IsNullOrWhiteSpace(entry.Source) || entry.Output is null ||
                !double.IsFinite(entry.Seconds) || entry.Seconds < 0 ||
                (entry.Status != "BUILD_ERROR" && !IsOutcome(entry.Status)))
            {
                throw new InvalidDataException("Invalid protocol mutation observation.");
            }
        }

        if (Status == "succeeded" && (failedBaseline || Mutants.Count == 0 ||
                                      Mutants.Any(item =>
                                          item.Status is not ("KILLED(schedule)" or "KILLED(property)"))))
        {
            throw new InvalidDataException("Successful protocol mutation result has unsuccessful observations.");
        }
    }

    public byte[] Encode()
    {
        Validate();
        MessageBuilder message = new(CapnpWire.Limits);
        Wire.Result.Builder root = Wire.Result.InitRoot(message);
        root.SetVersion(Baseline.Any(item => item.Status == "BUILD_ERROR") ? (ushort)2 : (ushort)1);
        root.SetTrialJournal(TrialJournal);
        root.SetDefinitionDocumentId(DefinitionDocumentId);
        root.SetStatus(Status);
        root.SetReportSha256(ReportSha256);
        Wire.Result.BaselineListBuilder baseline = root.InitBaseline(Baseline.Count);
        for (int i = 0; i < Baseline.Count; i++)
        {
            MutationBaselineEvidence entry = Baseline[i];
            baseline[i].SetName(entry.Name);
            baseline[i].SetStatus(entry.Status);
            baseline[i].SetOutput(entry.Output);
        }

        Wire.Result.MutantsListBuilder mutants = root.InitMutants(Mutants.Count);
        for (int i = 0; i < Mutants.Count; i++)
        {
            MutationObservationEvidence entry = Mutants[i];
            mutants[i].SetName(entry.Name);
            mutants[i].SetModel(entry.Model);
            mutants[i].SetSource(entry.Source);
            mutants[i].SetStatus(entry.Status);
            mutants[i].SetSeconds(entry.Seconds);
            mutants[i].SetOutput(entry.Output);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    public static MutationResultEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Result.Reader root = Wire.Result.ReadRoot(FrameCodec.Read(frame, CapnpWire.Limits));
        if (root.Version is not (1 or 2) || root.Baseline.Count > CapnpWire.MaxCollection ||
            root.Mutants.Count > CapnpWire.MaxCollection)
        {
            throw new InvalidDataException("Unsupported protocol mutation result.");
        }

        List<MutationBaselineEvidence> baseline = new(root.Baseline.Count);
        foreach (Wire.Baseline.Reader entry in root.Baseline)
        {
            baseline.Add(new(Required(entry.DecodeName()), Required(entry.DecodeStatus()),
                Required(entry.DecodeOutput())));
        }

        List<MutationObservationEvidence> mutants = new(root.Mutants.Count);
        foreach (Wire.Observation.Reader entry in root.Mutants)
        {
            mutants.Add(new(Required(entry.DecodeName()), Required(entry.DecodeModel()), Required(entry.DecodeSource()),
                Required(entry.DecodeStatus()), entry.Seconds, Required(entry.DecodeOutput())));
        }

        MutationResultEvidence value = new(Required(root.DecodeTrialJournal()),
            Required(root.DecodeDefinitionDocumentId()),
            Required(root.DecodeStatus()), Required(root.DecodeReportSha256()), baseline, mutants);
        return frame.SequenceEqual(value.Encode())
            ? value
            : throw new InvalidDataException("Noncanonical protocol mutation result.");
    }

    private static string Required(string? value) =>
        value ?? throw new InvalidDataException("Missing protocol mutation field.");
}