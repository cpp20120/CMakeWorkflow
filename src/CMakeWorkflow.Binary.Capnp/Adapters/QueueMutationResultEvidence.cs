using Capnp.Managed;
using Wire = Capnp.Generated.QueueMutationEvidence;

namespace CMakeWorkflow.Binary.Capnp;

public sealed record QueueMutationObservationEvidence(string Name, string Status, string Output);

public sealed record QueueMutationCompileFailureEvidence(string Name, int ExitCode, bool TimedOut, string Output);

/// <summary>Ordered queue-mutation observations and an optional observed compiler failure.</summary>
public sealed record QueueMutationResultEvidence(
    string TrialJournal,
    string DefinitionDocumentId,
    string Status,
    string ReportSha256,
    IReadOnlyList<QueueMutationObservationEvidence> Observations,
    QueueMutationCompileFailureEvidence? CompileFailure)
{
    private static readonly string[] VariantNames =
    [
        "baseline", "discard-push-payload", "discard-pop-payload", "lie-about-full-push", "lie-about-successful-pop"
    ];

    private void Validate()
    {
        if (!Guid.TryParseExact(TrialJournal, "N", out Guid id) || id == Guid.Empty ||
            id.ToString("N") != TrialJournal ||
            !MutationResultEvidence.IsDigest(DefinitionDocumentId) || !MutationResultEvidence.IsDigest(ReportSha256) ||
            Status is not ("succeeded" or "failed" or "canceled") || Observations.Count > VariantNames.Length ||
            (Observations.Count == 0 && CompileFailure is null))
        {
            throw new InvalidDataException("Invalid queue mutation result.");
        }

        for (int i = 0; i < Observations.Count; i++)
        {
            QueueMutationObservationEvidence entry = Observations[i];
            if (entry.Name != VariantNames[i] || entry.Output is null ||
                entry.Status is not ("PASS" or "TIMEOUT" or "KILLED(assertion)") ||
                (i > 0 && Observations[0].Status != "PASS"))
            {
                throw new InvalidDataException("Queue mutation observations are not an admitted ordered prefix.");
            }
        }

        if (CompileFailure is { } failure && (Status != "failed" || Observations.Count >= VariantNames.Length ||
                                              failure.Name != VariantNames[Observations.Count] ||
                                              failure.Output is null ||
                                              (!failure.TimedOut && failure.ExitCode == 0) || (Observations.Count > 0 &&
                                                  Observations[0].Status != "PASS")))
        {
            throw new InvalidDataException("Invalid observed queue mutation compiler failure.");
        }

        if (Status == "succeeded" && (CompileFailure is not null || Observations.Count != VariantNames.Length ||
                                      Observations[0].Status != "PASS" || Observations.Skip(1)
                                          .Any(entry => entry.Status != "KILLED(assertion)")))
        {
            throw new InvalidDataException("Successful queue mutation result is incomplete or unsuccessful.");
        }
    }

    public byte[] Encode()
    {
        Validate();
        MessageBuilder message = new(CapnpWire.Limits);
        Wire.Result.Builder root = Wire.Result.InitRoot(message);
        root.SetVersion(1);
        root.SetTrialJournal(TrialJournal);
        root.SetDefinitionDocumentId(DefinitionDocumentId);
        root.SetStatus(Status);
        root.SetReportSha256(ReportSha256);
        Wire.Result.ObservationsListBuilder entries = root.InitObservations(Observations.Count);
        for (int i = 0; i < Observations.Count; i++)
        {
            QueueMutationObservationEvidence entry = Observations[i];
            entries[i].SetName(entry.Name);
            entries[i].SetStatus(entry.Status);
            entries[i].SetOutput(entry.Output);
        }

        if (CompileFailure is { } failure)
        {
            root.SetCompileFailedVariant(failure.Name);
            root.SetCompileExitCode(failure.ExitCode);
            root.SetCompileTimedOut(failure.TimedOut);
            root.SetCompileOutput(failure.Output);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    public static QueueMutationResultEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Result.Reader root = Wire.Result.ReadRoot(FrameCodec.Read(frame, CapnpWire.Limits));
        if (root.Version != 1 || root.Observations.Count > VariantNames.Length)
        {
            throw new InvalidDataException("Unsupported queue mutation result.");
        }

        List<QueueMutationObservationEvidence> observations = new(root.Observations.Count);
        foreach (Wire.Observation.Reader entry in root.Observations)
        {
            observations.Add(new(Required(entry.DecodeName()), Required(entry.DecodeStatus()),
                Required(entry.DecodeOutput())));
        }

        QueueMutationCompileFailureEvidence? failure = root.DecodeCompileFailedVariant() is { } name
            ? new(name, root.CompileExitCode, root.CompileTimedOut, Required(root.DecodeCompileOutput()))
            : null;
        QueueMutationResultEvidence value = new(Required(root.DecodeTrialJournal()),
            Required(root.DecodeDefinitionDocumentId()),
            Required(root.DecodeStatus()), Required(root.DecodeReportSha256()), observations, failure);
        return frame.SequenceEqual(value.Encode())
            ? value
            : throw new InvalidDataException("Noncanonical queue mutation result.");
    }

    private static string Required(string? value) =>
        value ?? throw new InvalidDataException("Missing queue mutation field.");
}