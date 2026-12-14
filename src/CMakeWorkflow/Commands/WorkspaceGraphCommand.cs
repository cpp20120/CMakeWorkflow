using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Commands;

internal static class WorkspaceGraphCommand
{
    internal static Task<int> ExecuteAsync(WorkspaceCatalog catalog, string[] arguments, CancellationToken ct) =>
        arguments switch
        {
            [
                    "graph", "inspect" or "verify", string workspace, "--resource", string domain, string kind,
                    string native, .. string[] options
                ] =>
                InspectAsync(catalog, workspace, new(new(WorkspaceIdentity.Parse(domain)), ParseKind(kind), native),
                    arguments[1] == "verify", false, options, ct),
            ["graph", "inspect" or "verify", string workspace, .. string[] options] =>
                InspectAsync(catalog, workspace, null, arguments[1] == "verify", false, options, ct),
            ["graph", "references", string workspace, string domain, string kind, string native, .. string[] options] =>
                InspectAsync(catalog, workspace, new(new(WorkspaceIdentity.Parse(domain)), ParseKind(kind), native),
                    false, true, options, ct),
            ["graph", "coverage", string workspace, .. string[] retention] =>
                RetentionAsync(catalog, workspace, "coverage", null, retention, ct),
            ["retention", "roots" or "inspect" or "verify", string workspace, .. string[] retention] =>
                RetentionAsync(catalog, workspace, arguments[1], null, retention, ct),
            [
                    "retention", "evaluate", string workspace, "--resource", string domain, string kind, string native,
                    .. string[] options
                ] =>
                EvaluateAsync(catalog, workspace, new(new(WorkspaceIdentity.Parse(domain)), ParseKind(kind), native),
                    options, ct),
            ["retention", "evaluate", string workspace, .. string[] options] =>
                EvaluateAsync(catalog, workspace, null, options, ct),
            [
                    "retention", "explain", string workspace, string domain, string kind, string native,
                    .. string[] retention
                ] =>
                RetentionAsync(catalog, workspace, "explain",
                    new(new(WorkspaceIdentity.Parse(domain)), ParseKind(kind), native), retention, ct),
            ["retention", .. string[] mutations] => WorkspaceRetentionCommand.ExecuteAsync(catalog, mutations, ct),
            ["ownership", "inspect", string workspace, .. string[] options] =>
                InspectAsync(catalog, workspace, null, false, false, options, ct),
            _ => Task.FromResult(CliUsage.Write())
        };

    internal static ResourceKind ParseKind(string value) =>
        Enum.TryParse(value, ignoreCase: true, out ResourceKind kind) && Enum.IsDefined(kind) &&
        kind != ResourceKind.None
            ? kind
            : throw new ArgumentException("Unknown resource kind.", nameof(value));

    private static async Task<int> InspectAsync(WorkspaceCatalog catalog, string workspace, ResourceIdentity? root,
        bool verify,
        bool direct, string[] args, CancellationToken ct)
    {
        GraphOptions options = ParseOptions(args);
        if (!options.Workspaces.IsEmpty || options.ExpectedGeneration is not null)
        {
            throw new ArgumentException("Multi-Workspace scope and generation matching require an inventory command.");
        }

        if (verify && !options.Offline)
        {
            throw new ArgumentException("Graph verification requires --offline.");
        }

        WorkspaceGraphInspectionResult inspected = await WorkspaceGraphInspection.InspectAsync(catalog,
            new(WorkspaceIdentity.Parse(workspace)),
            root, options.Offline, options.Budget with { DirectReferences = direct }, ct);
        WorkspaceGraphScope scope = inspected.Scope;
        WorkspaceGraphProjection projection = new(1, scope.Workspace, scope.Root, root ?? scope.Root, scope.Bindings,
            inspected.Graph);
        Console.WriteLine(JsonSerializer.Serialize(projection, WorkspaceGraphJson.Default.WorkspaceGraphProjection));
        return verify && !inspected.Graph.Complete ? 1 : 0;
    }

    private static async Task<int> RetentionAsync(WorkspaceCatalog catalog, string workspace, string command,
        ResourceIdentity? resource,
        string[] args, CancellationToken ct)
    {
        GraphOptions options = ParseOptions(args);
        bool verify = command == "verify";
        if ((verify || command == "explain" || options.ExpectedGeneration is not null) && !options.Offline)
        {
            throw new ArgumentException("Verification, explanation and generation matching require --offline.");
        }

        WorkspaceGraphInspectionResult inspected = await WorkspaceGraphInspection.InspectInventoryAsync(catalog,
            [new(WorkspaceIdentity.Parse(workspace)), .. options.Workspaces], options.Offline, options.Budget, ct);
        ResourceGraphResult graph = inspected.Graph;
        bool stale = options.ExpectedGeneration is { } expected && graph.Generation?.Sha256 != expected;
        ResourceGraphResult analysisGraph = stale
            ? graph with
            {
                Generation = null,
                Complete = false,
                Diagnostics = graph.Diagnostics.Add(new(GraphProblem.InconsistentSnapshot,
                    "Expected observation generation is stale or unavailable."))
            }
            : graph;
        RetentionAnalysisResult analysis = RetentionReachability.Analyze(analysisGraph, resource, ct: ct);
        if (command is not ("inspect" or "verify"))
        {
            analysis = analysis with { Resources = [] };
        }

        WorkspaceRetentionProjection result = new(1, graph.Scope!, graph.Consistency, graph.Generation, graph.Providers,
            graph.Roots,
            [
                .. graph.References.Where(static item =>
                    item.Resolution is not (TargetResolution.Resolved or TargetResolution.MissingOptional))
            ],
            analysis);
        Console.WriteLine(JsonSerializer.Serialize(result, WorkspaceGraphJson.Default.WorkspaceRetentionProjection));
        return (verify && !analysis.Complete) || stale ? 1 : 0;
    }

    private static async Task<int> EvaluateAsync(WorkspaceCatalog catalog, string workspace, ResourceIdentity? resource,
        string[] args,
        CancellationToken ct)
    {
        GraphOptions options = ParseOptions(args);
        if (options.ExpectedGeneration is not null && !options.Offline)
        {
            throw new ArgumentException("Matching an observation generation requires --offline.");
        }

        WorkspaceGraphInspectionResult inspected = await WorkspaceGraphInspection.InspectInventoryAsync(catalog,
            [new(WorkspaceIdentity.Parse(workspace)), .. options.Workspaces], options.Offline, options.Budget, ct);
        ResourceGraphResult graph = inspected.Graph;
        bool stale = options.ExpectedGeneration is { } expected && graph.Generation?.Sha256 != expected;
        if (stale)
        {
            graph = graph with
            {
                Complete = false,
                Generation = null,
                Diagnostics = graph.Diagnostics.Add(new(GraphProblem.InconsistentSnapshot,
                    "Expected observation generation is stale or unavailable."))
            };
        }

        RetentionEvaluation evaluation = RetentionPolicyEvaluator.Evaluate(graph, inspected.Retention,
            TimeProvider.System.GetUtcNow(), resource, ct);
        WorkspaceRetentionEvaluationProjection projection = new(1, graph.Scope!, graph.Consistency, graph.Providers,
            graph.Roots, evaluation);
        Console.WriteLine(JsonSerializer.Serialize(projection,
            WorkspaceGraphJson.Default.WorkspaceRetentionEvaluationProjection));
        return stale ? 1 : 0;
    }

    private sealed record GraphOptions(
        bool Offline,
        ResourceGraphOptions Budget,
        ImmutableArray<WorkspaceId> Workspaces,
        string? ExpectedGeneration);

    private static GraphOptions ParseOptions(string[] args)
    {
        bool offline = false;
        int resources = 10_000;
        int references = 40_000;
        long bytes = 256L * 1024 * 1024;
        ImmutableArray<WorkspaceId>.Builder workspaces = ImmutableArray.CreateBuilder<WorkspaceId>();
        string? expected = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--offline":
                    offline = true;
                    break;
                case "--max-resources" when i + 1 < args.Length:
                    resources = int.Parse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture);
                    break;
                case "--max-references" when i + 1 < args.Length:
                    references = int.Parse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture);
                    break;
                case "--max-read-bytes" when i + 1 < args.Length:
                    bytes = long.Parse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture);
                    break;
                case "--workspace" when i + 1 < args.Length:
                    workspaces.Add(new(WorkspaceIdentity.Parse(args[++i])));
                    break;
                case "--expected-generation" when i + 1 < args.Length:
                    expected = WorkspaceIdentity.RequireDigest(args[++i]);
                    break;
                default:
                    throw new ArgumentException("Unknown graph option: " + args[i], nameof(args));
            }
        }

        return new(offline, new(resources, references, MaxReadBytes: bytes), workspaces.ToImmutable(), expected);
    }
}

internal sealed record WorkspaceGraphProjection(
    int SchemaVersion,
    WorkspaceDescriptor Workspace,
    ResourceIdentity WorkspaceRoot,
    ResourceIdentity InspectionRoot,
    ImmutableArray<WorkspaceStorageBinding> StorageUsage,
    ResourceGraphResult Graph);

internal sealed record WorkspaceRetentionProjection(
    int SchemaVersion,
    GraphInspectionScope Scope,
    GraphConsistency Consistency,
    GraphObservationGeneration? Generation,
    ImmutableArray<ReferenceProviderCoverage> Coverage,
    ImmutableArray<ObservedRetentionRoot> Roots,
    ImmutableArray<InspectedReference> UnresolvedReferences,
    RetentionAnalysisResult Analysis);

internal sealed record WorkspaceRetentionEvaluationProjection(
    int SchemaVersion,
    GraphInspectionScope Scope,
    GraphConsistency Consistency,
    ImmutableArray<ReferenceProviderCoverage> Coverage,
    ImmutableArray<ObservedRetentionRoot> Roots,
    RetentionEvaluation Evaluation);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(WorkspaceGraphProjection))]
[JsonSerializable(typeof(WorkspaceRetentionProjection))]
[JsonSerializable(typeof(WorkspaceRetentionEvaluationProjection))]
internal sealed partial class WorkspaceGraphJson : JsonSerializerContext;