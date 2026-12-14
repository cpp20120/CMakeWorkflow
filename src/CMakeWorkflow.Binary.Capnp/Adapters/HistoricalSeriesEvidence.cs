using Capnp.Managed;
using Wire = Capnp.Generated.HistoricalSeries;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>Immutable configuration and child order of a historical seed series.</summary>
public sealed record HistoricalSeriesAdmission(
    string SourceDirectory,
    string Algorithm,
    string Strategy,
    string Scope,
    int TimingTrials,
    int StatTrials,
    int Jobs,
    IReadOnlyList<uint> Seeds)
{
    public byte[] Encode()
    {
        if (Seeds.Count is < 2 or > CapnpWire.MaxCollection || Seeds.Distinct().Count() != Seeds.Count ||
            TimingTrials is < 1 or > 1000 || StatTrials is < 1 or > 1000 || Jobs < 1)
        {
            throw new InvalidDataException("Invalid historical seed series admission.");
        }

        MessageBuilder message = new(HistoricalAuthorityCodec.Limits);
        Wire.Admission.Builder root = Wire.Admission.InitRoot(message);
        root.SetVersion(1);
        root.SetSourceDirectory(HistoricalAuthorityCodec.Required(SourceDirectory));
        root.SetAlgorithm(HistoricalAuthorityCodec.Required(Algorithm));
        root.SetStrategy(HistoricalAuthorityCodec.Required(Strategy));
        root.SetScope(HistoricalAuthorityCodec.Required(Scope));
        root.SetTimingTrials((uint)TimingTrials);
        root.SetStatTrials((uint)StatTrials);
        root.SetJobs((uint)Jobs);
        Wire.Admission.SeedsListBuilder seeds = root.InitSeeds(Seeds.Count);
        for (int i = 0; i < Seeds.Count; i++)
        {
            seeds.Set(i, Seeds[i]);
        }

        return HistoricalAuthorityCodec.Frame(message);
    }

    public static HistoricalSeriesAdmission Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Admission.Reader root = Wire.Admission.ReadRoot(FrameCodec.Read(frame, HistoricalAuthorityCodec.Limits));
        if (root.Version != 1 || root.Seeds.Count > CapnpWire.MaxCollection || root.TimingTrials > 1000 ||
            root.StatTrials > 1000 || root.Jobs > int.MaxValue)
        {
            throw new InvalidDataException("Unsupported historical seed series admission.");
        }

        uint[] seeds = new uint[root.Seeds.Count];
        for (int i = 0; i < seeds.Length; i++)
        {
            seeds[i] = root.Seeds[i];
        }

        HistoricalSeriesAdmission admission = new(root.DecodeSourceDirectory() ?? "", root.DecodeAlgorithm() ?? "",
            root.DecodeStrategy() ?? "", root.DecodeScope() ?? "", (int)root.TimingTrials, (int)root.StatTrials,
            (int)root.Jobs, Array.AsReadOnly(seeds));
        HistoricalAuthorityCodec.Canonical(frame, admission.Encode());
        return admission;
    }
}

/// <summary>Verified successful child completion of a seed series.</summary>
public sealed record HistoricalSeriesChild(uint Seed, HistoricalDocumentReference Completion);

/// <summary>Ordered terminal membership and source identity of a successful historical seed series.</summary>
public sealed record HistoricalSeriesCompletion(
    HistoricalDocumentReference Admission,
    string SourceIdentity,
    IReadOnlyList<HistoricalSeriesChild> Children)
{
    public byte[] Encode()
    {
        if (!HistoricalAuthorityCodec.ScheduleDigest(SourceIdentity) ||
            Children.Count is < 2 or > CapnpWire.MaxCollection ||
            Children.Select(child => child.Seed).Distinct().Count() != Children.Count ||
            Children.Select(child => child.Completion.Document).Distinct(StringComparer.Ordinal).Count() !=
            Children.Count)
        {
            throw new InvalidDataException("Invalid historical seed series completion.");
        }

        HistoricalSeriesCodec.Require(Admission);
        MessageBuilder message = new(HistoricalAuthorityCodec.Limits);
        Wire.Completion.Builder root = Wire.Completion.InitRoot(message);
        root.SetVersion(1);
        root.SetAdmissionDocument(Admission.Document);
        root.SetAdmissionBlob(Admission.Blob);
        root.SetSourceIdentity(SourceIdentity);
        Wire.Completion.ChildrenListBuilder children = root.InitChildren(Children.Count);
        for (int i = 0; i < Children.Count; i++)
        {
            HistoricalSeriesChild child = Children[i];
            HistoricalSeriesCodec.Require(child.Completion);
            children[i].SetSeed(child.Seed);
            children[i].SetDocument(child.Completion.Document);
            children[i].SetBlob(child.Completion.Blob);
        }

        return HistoricalAuthorityCodec.Frame(message);
    }

    public static HistoricalSeriesCompletion Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Completion.Reader root = Wire.Completion.ReadRoot(FrameCodec.Read(frame, HistoricalAuthorityCodec.Limits));
        if (root.Version != 1 || root.Children.Count > CapnpWire.MaxCollection)
        {
            throw new InvalidDataException("Unsupported historical seed series completion.");
        }

        List<HistoricalSeriesChild> children = new(root.Children.Count);
        foreach (Wire.Child.Reader child in root.Children)
        {
            children.Add(new(child.Seed, new(child.DecodeDocument() ?? "", child.DecodeBlob() ?? "")));
        }

        HistoricalSeriesCompletion completion = new(
            new(root.DecodeAdmissionDocument() ?? "", root.DecodeAdmissionBlob() ?? ""),
            root.DecodeSourceIdentity() ?? "", children.AsReadOnly());
        HistoricalAuthorityCodec.Canonical(frame, completion.Encode());
        return completion;
    }
}

/// <summary>Verified legacy identity and approval retained for a historical authority conversion.</summary>
public sealed record HistoricalMigrationEvidence(
    string Approval,
    string SourceHash,
    string LegacyCompletion,
    HistoricalDocumentReference Admission,
    string Backup)
{
    public byte[] Encode()
    {
        HistoricalSeriesCodec.Require(Admission);
        if (!HistoricalAuthorityCodec.Digest(Approval) || !HistoricalAuthorityCodec.ScheduleDigest(SourceHash) ||
            !HistoricalAuthorityCodec.ScheduleDigest(LegacyCompletion))
        {
            throw new InvalidDataException("Invalid historical migration identity.");
        }

        MessageBuilder message = new(HistoricalAuthorityCodec.Limits);
        Wire.Migration.Builder root = Wire.Migration.InitRoot(message);
        root.SetVersion(1);
        root.SetApproval(Approval);
        root.SetSourceHash(SourceHash);
        root.SetLegacyCompletion(LegacyCompletion);
        root.SetAdmissionDocument(Admission.Document);
        root.SetAdmissionBlob(Admission.Blob);
        root.SetBackup(HistoricalAuthorityCodec.Required(Backup));
        return HistoricalAuthorityCodec.Frame(message);
    }

    public static HistoricalMigrationEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Migration.Reader root = Wire.Migration.ReadRoot(FrameCodec.Read(frame, HistoricalAuthorityCodec.Limits));
        if (root.Version != 1)
        {
            throw new InvalidDataException("Unsupported historical migration evidence.");
        }

        HistoricalMigrationEvidence migration = new(root.DecodeApproval() ?? "", root.DecodeSourceHash() ?? "",
            root.DecodeLegacyCompletion() ?? "",
            new(root.DecodeAdmissionDocument() ?? "", root.DecodeAdmissionBlob() ?? ""),
            root.DecodeBackup() ?? "");
        HistoricalAuthorityCodec.Canonical(frame, migration.Encode());
        return migration;
    }
}

internal static class HistoricalSeriesCodec
{
    internal static void Require(HistoricalDocumentReference reference)
    {
        if (!HistoricalAuthorityCodec.Digest(reference.Document) || !HistoricalAuthorityCodec.Digest(reference.Blob))
        {
            throw new InvalidDataException("Invalid historical document reference.");
        }
    }
}