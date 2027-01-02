using System.Collections.Immutable;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Developer.Workspaces;

public sealed partial class LocalWorkspaceAdministration
{
    /// <summary>Returns the inspected graph and its observed authority scope from the same observation.</summary>
    public async Task<WorkspaceGraphObservation> InspectGraphScopeAsync(WorkspaceId workspace, bool offline,
        ResourceGraphOptions? options = null, ResourceIdentity? root = null, CancellationToken ct = default)
    {
        WorkspaceGraphInspectionResult observed = await WorkspaceGraphInspection.InspectAsync(Catalog, workspace,
            root, offline, options ?? new(), ct);
        return new(observed.Scope.Workspace, observed.Scope.Root, root ?? observed.Scope.Root, observed.Scope.Bindings,
            observed.Graph);
    }

    /// <summary>Analyzes observed retention reachability; a required generation mismatch is fail-closed.</summary>
    public async Task<WorkspaceRetentionAnalysis> AnalyzeRetentionAsync(ImmutableArray<WorkspaceId> workspaces,
        bool offline, ResourceGraphOptions? options = null, ResourceIdentity? resource = null,
        string? expectedGeneration = null, CancellationToken ct = default)
    {
        if (resource is not null && !offline)
        {
            throw new ArgumentException("Retention explanation requires an offline observation.", nameof(offline));
        }

        WorkspaceInventoryObservation observed = await ObserveForRetentionAsync(workspaces, offline, options,
            expectedGeneration, ct);
        bool stale = IsStale(observed.Graph, expectedGeneration);
        RetentionAnalysisResult analysis = RetentionReachability.Analyze(RequireGeneration(observed.Graph, stale),
            resource, ct: ct);
        return new(observed.Graph, analysis, stale);
    }

    /// <summary>Evaluates effective policy and holds using the observed authority and one clock instant.</summary>
    public async Task<WorkspaceRetentionEvaluation> EvaluateRetentionAsync(ImmutableArray<WorkspaceId> workspaces,
        bool offline, ResourceGraphOptions? options = null, ResourceIdentity? resource = null,
        string? expectedGeneration = null, TimeProvider? clock = null, CancellationToken ct = default)
    {
        WorkspaceInventoryObservation observed = await ObserveForRetentionAsync(workspaces, offline, options,
            expectedGeneration, ct);
        bool stale = IsStale(observed.Graph, expectedGeneration);
        ResourceGraphResult graph = RequireGeneration(observed.Graph, stale);
        RetentionEvaluation evaluation = RetentionPolicyEvaluator.Evaluate(graph, observed.Retention,
            (clock ?? TimeProvider.System).GetUtcNow(), resource, ct);
        return new(graph, evaluation, stale);
    }

    private Task<WorkspaceInventoryObservation> ObserveForRetentionAsync(ImmutableArray<WorkspaceId> workspaces,
        bool offline, ResourceGraphOptions? options, string? expectedGeneration, CancellationToken ct)
    {
        if (expectedGeneration is not null)
        {
            _ = WorkspaceIdentity.RequireDigest(expectedGeneration);
            if (!offline)
            {
                throw new ArgumentException("Matching an observation generation requires --offline.", nameof(offline));
            }
        }

        return ObserveInventoryAsync(workspaces, offline, options, ct);
    }

    private static bool IsStale(ResourceGraphResult graph, string? expectedGeneration) =>
        expectedGeneration is not null && graph.Generation?.Sha256 != expectedGeneration;

    private static ResourceGraphResult RequireGeneration(ResourceGraphResult graph, bool stale) => stale
        ? graph with
        {
            Complete = false,
            Generation = null,
            Diagnostics = graph.Diagnostics.Add(new(GraphProblem.InconsistentSnapshot,
                "Expected observation generation is stale or unavailable."))
        }
        : graph;
}

public sealed record WorkspaceGraphObservation(
    WorkspaceDescriptor Workspace,
    ResourceIdentity WorkspaceRoot,
    ResourceIdentity InspectionRoot,
    ImmutableArray<WorkspaceStorageBinding> StorageUsage,
    ResourceGraphResult Graph);

public sealed record WorkspaceRetentionAnalysis(ResourceGraphResult Observation, RetentionAnalysisResult Analysis,
    bool GenerationMismatch);

public sealed record WorkspaceRetentionEvaluation(ResourceGraphResult Observation, RetentionEvaluation Evaluation,
    bool GenerationMismatch);
