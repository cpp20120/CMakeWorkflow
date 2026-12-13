using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Storage.Documents;

public readonly record struct BlobId
{
    public BlobId(string value)
    {
        Value = ArtifactStoreFiles.NormalizeDigest(value);
    }

    public string Value { get; }
    public override string ToString() => Value;
}

public readonly record struct CanonicalDigest
{
    public CanonicalDigest(string value)
    {
        Value = ArtifactStoreFiles.NormalizeDigest(value);
    }

    public string Value { get; }
    public override string ToString() => Value;
}

public readonly record struct LegacyDigest
{
    public LegacyDigest(string value)
    {
        Value = ArtifactStoreFiles.NormalizeDigest(value);
    }

    public string Value { get; }
    public override string ToString() => Value;
}

/// <summary>SHA-256 in the domain-separated cmwf-document-v1 logical identity scheme.</summary>
public readonly record struct DocumentId
{
    public const string Scheme = "cmwf-document-v1";

    public DocumentId(string value)
    {
        Value = ArtifactStoreFiles.NormalizeDigest(value);
    }

    public string Value { get; }
    public override string ToString() => Value;
}

public enum DocumentCodec
{
    None,
    WorkflowJson = 1,
    WorkflowCapnp = 2,
    ProductionWorkflowCapnp = 3,
    ExecutionPlanCapnp = 4,
    ExecutionReportCapnp = 5,
    PipelineManifestCapnp = 6,
    FuzzResultCapnp = 7,
    FuzzCorpusCapnp = 8,
    HistoricalScheduleCapnp = 9,
    FuzzDefinitionCapnp = 10,
    MutationDefinitionCapnp = 11,
    MutationResultCapnp = 12,
    QueueMutationDefinitionCapnp = 13,
    QueueMutationResultCapnp = 14,
    WeakMemoryDefinitionCapnp = 15,
    WeakMemoryResultCapnp = 16,
    HistoricalNumericalCapnp = 17,
    HistoricalSealCapnp = 18,
    HistoricalAdmissionCapnp = 19,
    HistoricalResultCapnp = 20,
    HistoricalCompletionCapnp = 21,
    HistoricalSeriesAdmissionCapnp = 22,
    HistoricalSeriesCompletionCapnp = 23,
    HistoricalMigrationCapnp = 24,
    WorkspaceEvidenceCapnp = 25
}

public enum DocumentAccess
{
    Buffered,
    Mapped
}

public enum VerificationMode
{
    Full,
    StoredBytes
}

public sealed record DocumentDescriptor(
    DocumentId Id,
    DocumentCodec Codec,
    int SchemaVersion,
    BlobId Blob,
    CanonicalDigest? Canonical,
    long StoredLength)
{
    public string Kind => KindFor(Codec);
    public string Schema => SchemaFor(Codec);
    public string IdentityScheme { get; } = DocumentId.Scheme;
    public int DescriptorVersion { get; } = 1;
    public int CodecVersion { get; } = 1;
    public string Normalization => Codec == DocumentCodec.WorkflowJson ? "exact-json" : "official-canonical-segment";
    public LegacyDigest? Legacy => Codec == DocumentCodec.WorkflowJson ? new(Blob.Value) : null;

    internal static DocumentDescriptor Create(DocumentCodec codec, int version, BlobId blob, CanonicalDigest? canonical,
        long size)
    {
        if (!ArtifactStoreFiles.IsCanonicalHex(blob.Value, 64)
            || (canonical.HasValue && !ArtifactStoreFiles.IsCanonicalHex(canonical.Value.Value, 64))
            || size is < 1 or > WorkflowDocuments.MaxStoredBytes
            || !IsSupported(codec, version, canonical.HasValue, size))
        {
            throw new InvalidDataException("Invalid workflow document descriptor.");
        }

        string identity = string.Create(CultureInfo.InvariantCulture,
            $"{DocumentId.Scheme}\n{KindFor(codec)}\n{SchemaFor(codec)}\n{version}\n{(int)codec}\n1\n{canonical?.Value ?? blob.Value}");
        return new(new(Hash(Encoding.UTF8.GetBytes(identity))), codec, version, blob, canonical, size);
    }

    private static string KindFor(DocumentCodec codec) => codec switch
    {
        DocumentCodec.ExecutionPlanCapnp => "execution-plan",
        DocumentCodec.ExecutionReportCapnp => "execution-report",
        DocumentCodec.PipelineManifestCapnp => "pipeline-manifest",
        DocumentCodec.FuzzResultCapnp => "fuzz-result",
        DocumentCodec.FuzzCorpusCapnp => "fuzz-corpus",
        DocumentCodec.HistoricalScheduleCapnp => "historical-schedule",
        DocumentCodec.FuzzDefinitionCapnp => "fuzz-definition",
        DocumentCodec.MutationDefinitionCapnp => "mutation-definition",
        DocumentCodec.MutationResultCapnp => "mutation-result",
        DocumentCodec.QueueMutationDefinitionCapnp => "queue-mutation-definition",
        DocumentCodec.QueueMutationResultCapnp => "queue-mutation-result",
        DocumentCodec.WeakMemoryDefinitionCapnp => "weak-memory-definition",
        DocumentCodec.WeakMemoryResultCapnp => "weak-memory-result",
        DocumentCodec.HistoricalNumericalCapnp => "historical-numerical",
        DocumentCodec.HistoricalSealCapnp => "historical-seal",
        DocumentCodec.HistoricalAdmissionCapnp => "historical-admission",
        DocumentCodec.HistoricalResultCapnp => "historical-result",
        DocumentCodec.HistoricalCompletionCapnp => "historical-completion",
        DocumentCodec.HistoricalSeriesAdmissionCapnp => "historical-series-admission",
        DocumentCodec.HistoricalSeriesCompletionCapnp => "historical-series-completion",
        DocumentCodec.WorkspaceEvidenceCapnp => "workspace-evidence",
        DocumentCodec.HistoricalMigrationCapnp => "historical-migration",
        DocumentCodec.None or DocumentCodec.WorkflowJson or DocumentCodec.WorkflowCapnp
            or DocumentCodec.ProductionWorkflowCapnp => "workflow-manifest",
        _ => throw new ArgumentOutOfRangeException(nameof(codec))
    };

    private static string SchemaFor(DocumentCodec codec) => codec switch
    {
        DocumentCodec.ExecutionPlanCapnp => "cmwf.execution-plan",
        DocumentCodec.ExecutionReportCapnp => "cmwf.execution-report",
        DocumentCodec.PipelineManifestCapnp => "cmwf.pipeline-manifest",
        DocumentCodec.FuzzResultCapnp => "cmwf.fuzz-result",
        DocumentCodec.FuzzCorpusCapnp => "cmwf.fuzz-corpus",
        DocumentCodec.HistoricalScheduleCapnp => "cmwf.historical-schedule",
        DocumentCodec.FuzzDefinitionCapnp => "cmwf.fuzz-definition",
        DocumentCodec.MutationDefinitionCapnp => "cmwf.mutation-definition",
        DocumentCodec.MutationResultCapnp => "cmwf.mutation-result",
        DocumentCodec.QueueMutationDefinitionCapnp => "cmwf.queue-mutation-definition",
        DocumentCodec.QueueMutationResultCapnp => "cmwf.queue-mutation-result",
        DocumentCodec.WeakMemoryDefinitionCapnp => "cmwf.weak-memory-definition",
        DocumentCodec.WeakMemoryResultCapnp => "cmwf.weak-memory-result",
        DocumentCodec.HistoricalNumericalCapnp => "cmwf.historical-numerical",
        DocumentCodec.HistoricalSealCapnp => "cmwf.historical-seal",
        DocumentCodec.HistoricalAdmissionCapnp => "cmwf.historical-admission",
        DocumentCodec.HistoricalResultCapnp => "cmwf.historical-result",
        DocumentCodec.HistoricalCompletionCapnp => "cmwf.historical-completion",
        DocumentCodec.HistoricalSeriesAdmissionCapnp => "cmwf.historical-series-admission",
        DocumentCodec.HistoricalSeriesCompletionCapnp => "cmwf.historical-series-completion",
        DocumentCodec.WorkspaceEvidenceCapnp => "cmwf.workspace-evidence",
        DocumentCodec.HistoricalMigrationCapnp => "cmwf.historical-migration",
        DocumentCodec.ProductionWorkflowCapnp => "cmwf.production-workflow",
        DocumentCodec.None or DocumentCodec.WorkflowJson or DocumentCodec.WorkflowCapnp => "cmwf.workflow",
        _ => throw new ArgumentOutOfRangeException(nameof(codec))
    };

    private static bool IsSupported(DocumentCodec codec, int version, bool canonical, long size) => codec switch
    {
        DocumentCodec.WorkflowJson => version is 1 or 2 && !canonical,
        DocumentCodec.WorkflowCapnp => version == 2 && canonical && size >= 16,
        DocumentCodec.ProductionWorkflowCapnp => version is 1 or 2 && canonical && size >= 16,
        DocumentCodec.ExecutionPlanCapnp or DocumentCodec.ExecutionReportCapnp or DocumentCodec.PipelineManifestCapnp
            or DocumentCodec.FuzzResultCapnp or DocumentCodec.FuzzCorpusCapnp or DocumentCodec.HistoricalScheduleCapnp
            or DocumentCodec.FuzzDefinitionCapnp
            or DocumentCodec.MutationDefinitionCapnp or DocumentCodec.MutationResultCapnp
            or DocumentCodec.QueueMutationDefinitionCapnp or DocumentCodec.QueueMutationResultCapnp
            or DocumentCodec.WeakMemoryDefinitionCapnp or DocumentCodec.WeakMemoryResultCapnp
            or DocumentCodec.HistoricalNumericalCapnp
            or DocumentCodec.HistoricalSealCapnp or DocumentCodec.HistoricalAdmissionCapnp
            or DocumentCodec.HistoricalResultCapnp or DocumentCodec.HistoricalCompletionCapnp
            or DocumentCodec.HistoricalSeriesAdmissionCapnp or DocumentCodec.HistoricalSeriesCompletionCapnp
            or DocumentCodec.HistoricalMigrationCapnp
            or DocumentCodec.WorkspaceEvidenceCapnp => version == 1 && canonical && size >= 16,
        DocumentCodec.None => false,
        _ => false
    };

    internal static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
}

public sealed record VerificationReport(
    bool ExactBytes,
    bool CanonicalSegment,
    bool Wire,
    bool SchemaProjection,
    bool Graph);

public sealed record MigrationResult(
    DocumentDescriptor Legacy,
    DocumentDescriptor Binary,
    string NormalizedProjectionSha256);

public readonly record struct CollectionResult(
    int DocumentsRemoved,
    int BlobsRemoved,
    int ActiveBlobs,
    int StagingFilesRemoved);