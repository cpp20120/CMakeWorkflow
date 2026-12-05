using System.Collections.Immutable;

namespace CMakeWorkflow.Storage.Documents.Workspaces.Graph;

public enum ResourceKind
{
    None, Workspace, StorageDomain, WorkspaceMutation, Operation, Document, Blob, SourceSnapshot, LoreObject,
    EnvironmentLock, HostIdentity, ActionKey, ArtifactManifest, Checkpoint, AdmissionSnapshot, HistoryRun,
    PipelineRun, Experiment, CampaignDefinition, CampaignResult, CampaignCorpus, ToolPackage, ToolInstallation,
    ProvisioningReceipt, SourceBundle, DocumentRetention
}

public readonly record struct ResourceIdentity(StorageDomainId Domain, ResourceKind Kind, string NativeId);
public readonly record struct ReferenceProviderId(string Value);

/// <summary>Domain routing preserves the original authority's identifier. An unbound target has no local domain ID.</summary>
public readonly record struct ResourceTarget(StorageDomainId? Domain, ResourceKind Kind, string NativeId, string? AuthorityHint = null)
{
    public static ResourceTarget From(ResourceIdentity identity) => new(identity.Domain, identity.Kind, identity.NativeId);
}

public enum ReferenceSemantics { Unknown, StrongRetaining, NonRetaining, DerivedIndex, Ownership, ExternalUnresolved }
public enum TargetExistence { Unknown, Optional, Required }
public enum TargetRetention { Unknown, Unretained, Retained }
public enum ResourceOwnershipMode { None, Exclusive, Shared }

public sealed record ResourceReference(ResourceIdentity Source, ResourceTarget Target, string Family, ReferenceSemantics Semantics,
    TargetExistence Existence, TargetRetention Retention);

public sealed record ResourceOwnership(ResourceIdentity Resource, WorkspaceId Workspace, ResourceOwnershipMode Mode,
    ReferenceProviderId Authority);

public enum ReferenceCoverage { Unknown, Complete, Partial, Unsupported, Unavailable, Limited }
public enum GraphConsistency { None, BestEffort, Offline }
public enum TargetResolution { None, Resolved, MissingRequired, MissingOptional, External, Unverified }
public enum GraphProblem { None, IncompleteProvider, UnknownSemantics, MissingRequired, UnresolvedExternal, Limit, Unverified, OwnershipConflict }

public sealed record ReferenceGap(string Family, ReferenceCoverage Coverage, string Detail);
public sealed record ReferenceProviderCoverage(ReferenceProviderId Provider, StorageDomainId Domain, string Schema,
    string Boundary, ReferenceCoverage Coverage, ImmutableArray<ResourceKind> CompleteResourceKinds, ImmutableArray<ReferenceGap> Gaps);
public sealed record InspectedReference(ReferenceProviderId Provider, ResourceReference Reference, TargetResolution Resolution);
public sealed record GraphDiagnostic(GraphProblem Problem, string Detail, ReferenceProviderId? Provider = null,
    ResourceIdentity? Resource = null);

public sealed record ResourceGraphOptions(int MaxResources = 10_000, int MaxReferences = 40_000, bool DirectReferences = false,
    long MaxReadBytes = 256L * 1024 * 1024);

public sealed record ResourceGraphResult(GraphConsistency Consistency, bool Complete, ImmutableArray<ResourceIdentity> Resources,
    ImmutableArray<InspectedReference> References, ImmutableArray<ResourceOwnership> Ownership,
    ImmutableArray<ReferenceProviderCoverage> Providers, ImmutableArray<GraphDiagnostic> Diagnostics);

/// <summary>Enumerates identities and outgoing references from one domain authority under the caller's consistency boundary.</summary>
public interface IResourceReferenceProvider
{
    ReferenceProviderId Id { get; }
    StorageDomainId Domain { get; }
    string Schema { get; }
    string ConsistencyBoundary { get; }
    ValueTask EnumerateAsync(ResourceGraphWriter writer, CancellationToken cancellationToken);
}
