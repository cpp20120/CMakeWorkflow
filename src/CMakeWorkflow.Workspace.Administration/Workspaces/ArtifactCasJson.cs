using System.Text.Json.Serialization;

namespace CMakeWorkflow.Developer.Workspaces;

public sealed record CasArtifact(
    string ArtifactId,
    string Role,
    string LogicalPath,
    string Digest,
    long Size,
    string MediaType);

public sealed record CasOperation(
    int SchemaVersion,
    string WorkspaceId,
    string OperationId,
    string? HostId,
    string ReportDigest,
    bool Pinned,
    IReadOnlyList<CasArtifact> Artifacts)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtifactManifestBlobId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeReportDocumentId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeReportBlobId { get; init; }

    public long LogicalBytes => Artifacts.Sum(a => a.Size);
    public long DistinctBytes => Artifacts.DistinctBy(a => a.Digest).Sum(a => a.Size);
}

public sealed record CasGcResult(
    bool Applied,
    long ReferencedBlobs,
    long CollectableBlobs,
    long CollectableBytes);

/// <summary>Existing action key policies. Import never rekeys entries.</summary>
public enum CasActionKeyPolicy
{
    None = 0,
    ExistingWorkload = 1,
    ManifestMappedSource = 2
}

/// <summary>Verified copy of a finalized artifact, written outside the store.</summary>
public sealed record CasArtifactDownload(string OperationId, string ArtifactId, string Path, string Sha256, long Size);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(CasOperation))]
[JsonSerializable(typeof(CasGcResult))]
internal sealed partial class ArtifactCasJson : JsonSerializerContext;