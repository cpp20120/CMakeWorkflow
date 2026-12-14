using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace CMakeWorkflow.Storage.Documents.Workspaces.Graph;

public enum RetentionRootKind
{
    None,
    WorkspaceEvidence,
    DocumentReference,
    DocumentPin,
    ActionCache,
    ArtifactIndex,
    ArtifactPin,
    CorpusInventory,
    OperationAdmission,
    ActiveExecution,
    RecoveryEvidence,
    PipelineEvidence,
    ControllerEvidence,
    CampaignEvidence,
    SourceSnapshot,
    ToolingEvidence,
    UnresolvedObligation,
    WorkspacePolicy,
    WorkspacePin,
    WorkspaceLease
}

public enum RetentionProtection
{
    Unknown,
    Authoritative,
    ActiveUsage,
    Recovery,
    Unresolved
}

/// <summary>One declaration made by the authority of Evidence. The target may be in a different registered domain.</summary>
public sealed record RetentionRoot(
    ResourceTarget Target,
    ResourceIdentity Evidence,
    ReferenceProviderId Authority,
    RetentionRootKind Kind,
    RetentionProtection Protection,
    string Reason,
    string Lifecycle,
    WorkspaceId? Workspace = null)
{
    public ResourceIdentity? NativeHold { get; init; }
}

public sealed record ObservedRetentionRoot(RetentionRoot Root, TargetResolution Resolution, string? Generation);

public sealed record GraphDeploymentObservation(WorkspaceId Workspace, string Location, string NativeId);

/// <summary>Selected local catalog revision vector and registered authority placements for an inventory scan.</summary>
public sealed record GraphInspectionScope(
    Guid Catalog,
    ImmutableArray<WorkspaceDescriptor> Workspaces,
    ImmutableArray<WorkspaceStorageBinding> Bindings,
    ImmutableArray<StorageDomainId> RequiredDomains,
    ImmutableArray<ReferenceGap> BoundaryGaps,
    bool HasOpenSharedAuthority = false)
{
    public ImmutableArray<GraphDeploymentObservation> Deployments { get; init; } = [];
    public string? RetentionAuthoritySha256 { get; init; }
}

public sealed record ResourceRetentionFact(
    ResourceIdentity Resource,
    RetentionFamily Family,
    DateTimeOffset? CompletedUtc = null);

public sealed record GraphObservationGeneration(int SchemaVersion, string Sha256);

public sealed record GraphObservationTimings(
    TimeSpan ProviderEnumeration,
    TimeSpan RootCollection,
    TimeSpan GraphConstruction)
{
    public TimeSpan GenerationConstruction { get; init; }
}

public enum RetentionClassification
{
    None,
    Retained,
    Protected,
    ReferencedOnly,
    UnreachableInVerifiedScope,
    Indeterminate,
    OutsideScope
}

/// <summary>Predecessors form a bounded witness forest. The root index addresses the observation's sorted roots.</summary>
public sealed record ResourceRetention(
    ResourceIdentity Resource,
    RetentionClassification Classification,
    int? RootIndex = null,
    ResourceIdentity? Predecessor = null,
    string? ViaFamily = null);

public sealed record RetentionExplanationStep(ResourceIdentity Source, ResourceIdentity Target, string Family);

public sealed record RetentionExplanation(int RootIndex, ImmutableArray<RetentionExplanationStep> Path);

public sealed record RetentionExplanationResult(
    ResourceIdentity Resource,
    RetentionClassification Classification,
    ImmutableArray<RetentionExplanation> Explanations,
    bool Truncated);

public sealed record RetentionAnalysisResult(
    bool Complete,
    GraphObservationGeneration? Generation,
    ImmutableArray<ResourceRetention> Resources,
    RetentionExplanationResult? Explanation,
    ImmutableArray<GraphDiagnostic> Diagnostics,
    [property: JsonIgnore] TimeSpan Traversal,
    [property: JsonIgnore] TimeSpan ExplanationConstruction)
{
    [JsonIgnore] public TimeSpan GenerationVerification { get; init; }
}