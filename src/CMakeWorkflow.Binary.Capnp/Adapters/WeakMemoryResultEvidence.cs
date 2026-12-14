using Capnp.Managed;
using Wire = Capnp.Generated.WeakMemoryEvidence;

namespace CMakeWorkflow.Binary.Capnp;

public sealed record WeakMemorySourceEvidence(string Path, string Sha256);

public sealed record WeakMemoryCheckEvidence(
    string Key,
    string Kind,
    bool MatchedExpectation,
    string Status,
    IReadOnlyList<string> Expected,
    int ExitCode,
    int? Executions,
    string? Search,
    int? ContextBound,
    int? Depth,
    string Adapter,
    string Output,
    bool? TimedOut);

public sealed record WeakMemoryBuildFailure(string Variant, string Output, bool TimedOut);

/// <summary>Observed checker results. Null counters and historical timeout absence are not zero or false.</summary>
public sealed record WeakMemoryResultEvidence(
    string TrialJournal,
    string DefinitionDocumentId,
    string Status,
    string ReportSha256,
    string? RelacyRevision,
    string? CompilerVersion,
    IReadOnlyList<WeakMemorySourceEvidence> Sources,
    IReadOnlyList<WeakMemoryCheckEvidence> Checks,
    WeakMemoryBuildFailure? BuildFailure,
    string? InfrastructureError)
{
    private void Validate()
    {
        if (!Guid.TryParseExact(TrialJournal, "N", out Guid id) || id == Guid.Empty ||
            id.ToString("N") != TrialJournal ||
            !MutationResultEvidence.IsDigest(DefinitionDocumentId) || !MutationResultEvidence.IsDigest(ReportSha256) ||
            Status is not ("succeeded" or "failed" or "canceled") || Sources.Count > CapnpWire.MaxCollection ||
            Checks.Count > CapnpWire.MaxCollection || (BuildFailure is { } failure &&
                                                       (string.IsNullOrWhiteSpace(failure.Variant) ||
                                                        failure.Output is null)))
        {
            throw new InvalidDataException("Invalid weak-memory result.");
        }

        HashSet<string> sources = new(StringComparer.Ordinal);
        foreach (WeakMemorySourceEvidence source in Sources)
        {
            if (string.IsNullOrWhiteSpace(source.Path) || !sources.Add(source.Path) ||
                !MutationResultEvidence.IsDigest(source.Sha256))
            {
                throw new InvalidDataException("Invalid weak-memory source digest.");
            }
        }

        HashSet<string> keys = new(StringComparer.Ordinal);
        bool failed = false;
        foreach (WeakMemoryCheckEvidence check in Checks)
        {
            int code = check.Status switch
            {
                "SUCCESS" => 0,
                "USER ASSERT FAILED" or "DATA RACE" => 86,
                "DEADLOCK" => 87,
                _ => -1
            };
            if (failed || string.IsNullOrWhiteSpace(check.Key) || !keys.Add(check.Key) ||
                check.Kind is not ("baseline" or "survivor-control" or "counterexample") ||
                string.IsNullOrWhiteSpace(check.Status) || check.Expected.Count is < 1 or > 16 ||
                check.Expected.Any(string.IsNullOrWhiteSpace) || check.Executions is < 0 || check.ContextBound is < 0 ||
                check.Depth is < 0 ||
                (check.Search is not null && check.Search is not ("sched_full" or "sched_bound")) ||
                (check.Search is null) != (check.ContextBound is null) ||
                (check.Search is null) != (check.Depth is null) ||
                string.IsNullOrWhiteSpace(check.Adapter) || check.Output is null ||
                (check.MatchedExpectation && (check.TimedOut == true || check.Search is null ||
                                              !check.Expected.Contains(check.Status) || check.ExitCode != code)))
            {
                throw new InvalidDataException("Invalid weak-memory check observation.");
            }

            failed = !check.MatchedExpectation;
        }

        if (Status == "succeeded" && (failed || Checks.Count == 0 || BuildFailure is not null ||
                                      InfrastructureError is not null || RelacyRevision is null ||
                                      CompilerVersion is null))
        {
            throw new InvalidDataException("Successful weak-memory result has incomplete or failed evidence.");
        }
    }

    public void VerifyPlan(WeakMemoryDefinitionEvidence definition, bool historical)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (historical)
        {
            if (definition.Plan.Count != 0)
            {
                throw new InvalidDataException("Historical weak-memory admission cannot claim a reconstructed plan.");
            }

            return;
        }

        if (definition.Plan.Count == 0 || Checks.Count > definition.Plan.Count ||
            (Status == "succeeded" && Checks.Count != definition.Plan.Count))
        {
            throw new InvalidDataException("Weak-memory result is not a valid observed prefix of admission.");
        }

        for (int i = 0; i < Checks.Count; i++)
        {
            if (Checks[i].Key != definition.Plan[i].Key ||
                !Checks[i].Expected.SequenceEqual(definition.Plan[i].Expected))
            {
                throw new InvalidDataException("Weak-memory check changed its admitted order or expectations.");
            }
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
        root.SetRelacyRevision(RelacyRevision);
        root.SetCompilerVersion(CompilerVersion);
        root.SetInfrastructureError(InfrastructureError);
        if (BuildFailure is { } failure)
        {
            root.SetBuildVariant(failure.Variant);
            root.SetBuildOutput(failure.Output);
            root.SetBuildTimedOut(failure.TimedOut);
        }

        Wire.Result.SourcesListBuilder sources = root.InitSources(Sources.Count);
        for (int i = 0; i < Sources.Count; i++)
        {
            sources[i].SetPath(Sources[i].Path);
            sources[i].SetSha256(Sources[i].Sha256);
        }

        Wire.Result.ChecksListBuilder checks = root.InitChecks(Checks.Count);
        for (int i = 0; i < Checks.Count; i++)
        {
            WeakMemoryCheckEvidence check = Checks[i];
            Wire.Check.Builder row = checks[i];
            row.SetKey(check.Key);
            row.SetKind(check.Kind);
            row.SetMatched(check.MatchedExpectation);
            row.SetStatus(check.Status);
            row.SetExitCode(check.ExitCode);
            row.SetExecutions(check.Executions ?? -1);
            row.SetSearch(check.Search);
            row.SetContextBound(check.ContextBound ?? -1);
            row.SetDepth(check.Depth ?? -1);
            row.SetTimedOut(check.TimedOut is null ? -1 : check.TimedOut.Value ? 1 : 0);
            row.SetAdapter(check.Adapter);
            row.SetOutput(check.Output);
            Wire.Check.ExpectedListBuilder expected = row.InitExpected(check.Expected.Count);
            for (int j = 0; j < check.Expected.Count; j++)
            {
                expected[j].SetValue(check.Expected[j]);
            }
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    public static WeakMemoryResultEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Result.Reader root = Wire.Result.ReadRoot(FrameCodec.Read(frame, CapnpWire.Limits));
        if (root.Version != 1 || root.Sources.Count > CapnpWire.MaxCollection ||
            root.Checks.Count > CapnpWire.MaxCollection)
        {
            throw new InvalidDataException("Unsupported weak-memory result.");
        }

        List<WeakMemorySourceEvidence> sources = new(root.Sources.Count);
        foreach (Wire.Source.Reader row in root.Sources)
        {
            sources.Add(new(Required(row.DecodePath()), Required(row.DecodeSha256())));
        }

        List<WeakMemoryCheckEvidence> checks = new(root.Checks.Count);
        foreach (Wire.Check.Reader row in root.Checks)
        {
            if (row.Expected.Count is < 1 or > 16 || row.TimedOut is < -1 or > 1)
            {
                throw new InvalidDataException("Invalid weak-memory check encoding.");
            }

            List<string> expected = new(row.Expected.Count);
            foreach (Wire.Expected.Reader item in row.Expected)
            {
                expected.Add(Required(item.DecodeValue()));
            }

            checks.Add(new(Required(row.DecodeKey()), Required(row.DecodeKind()), row.Matched,
                Required(row.DecodeStatus()),
                expected, row.ExitCode, Optional(row.Executions), row.DecodeSearch(), Optional(row.ContextBound),
                Optional(row.Depth),
                Required(row.DecodeAdapter()), Required(row.DecodeOutput()),
                row.TimedOut == -1 ? null : row.TimedOut == 1));
        }

        WeakMemoryResultEvidence result = new(Required(root.DecodeTrialJournal()),
            Required(root.DecodeDefinitionDocumentId()),
            Required(root.DecodeStatus()), Required(root.DecodeReportSha256()), root.DecodeRelacyRevision(),
            root.DecodeCompilerVersion(),
            sources, checks,
            root.DecodeBuildVariant() is { } variant
                ? new(variant, Required(root.DecodeBuildOutput()), root.BuildTimedOut)
                : null,
            root.DecodeInfrastructureError());
        return frame.SequenceEqual(result.Encode())
            ? result
            : throw new InvalidDataException("Noncanonical weak-memory result.");
    }

    private static int? Optional(int value) => value == -1 ? null : value;

    private static string Required(string? value) =>
        value ?? throw new InvalidDataException("Missing weak-memory field.");
}