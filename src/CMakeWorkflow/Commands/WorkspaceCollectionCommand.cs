using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Commands;

internal static partial class WorkspaceCollectionCommand
{
    internal static Task<int> ExecuteAsync(WorkspaceCatalog catalog, string[] args, CancellationToken ct) => args switch
    {
        ["execution", .. string[] execution] => ExecuteExecutionAsync(catalog, execution, ct),
        ["apply", string plan, "--plan-sha", string sha, "--operation", string operation, "--offline"] =>
            ApplyExecutionAsync(catalog, plan, sha, new(WorkspaceIdentity.Parse(operation)), null, ct),
        [
                "apply", string plan, "--plan-sha", string sha, "--operation", string operation, "--approval",
                string approval, "--offline"
            ] =>
            ApplyExecutionAsync(catalog, plan, sha, new(WorkspaceIdentity.Parse(operation)),
                WorkspaceIdentity.Parse(approval), ct),
        ["migrate", "--offline"] => Task.FromResult(Migrate(catalog, ct)),
        ["capabilities", string workspace] => Task.FromResult(Write(new CollectionCapabilities(1,
                CollectionPlanner.Capability,
                [
                    .. catalog.ListStorage(Workspace(workspace)).Select(static binding =>
                        new CollectionDomainCapability(binding.Domain, CollectionPlanner.Supports(binding.Domain)))
                ]),
            WorkspaceCollectionJson.Default.CollectionCapabilities)),
        ["inspect" or "candidates", string workspace, .. string[] options] =>
            InspectAsync(catalog, Parse(workspace, options), args[0] == "candidates", null, ct),
        ["explain", string workspace, string domain, string kind, string resource, .. string[] options] =>
            InspectAsync(catalog, Parse(workspace, options), true,
                new(new(WorkspaceIdentity.Parse(domain)), WorkspaceGraphCommand.ParseKind(kind), resource), ct),
        ["plan", string workspace, string path, "--operation", string operation, .. string[] options] =>
            PlanAsync(catalog, Parse(workspace, options), path, WorkspaceIdentity.Parse(operation), ct),
        ["show", string path] => ShowAsync(path, ct),
        [
                "approve", string path, "--plan-sha", string sha, "--operation", string operation, "--principal",
                string principal
            ] =>
            ApproveAsync(catalog, path, sha, WorkspaceIdentity.Parse(operation),
                new(WorkspaceIdentity.Parse(principal)), ct),
        ["verify", string path, "--offline"] => VerifyAsync(catalog, path, ct),
        ["status", string workspace, string sha] => Task.FromResult(Status(catalog, Workspace(workspace),
            WorkspaceIdentity.RequireDigest(sha))),
        ["receipt", string operation] => Task.FromResult(Write(
            catalog.FindCollectionReceipt(WorkspaceIdentity.Parse(operation)) ??
            throw new KeyNotFoundException("Collection receipt is absent."),
            WorkspaceCollectionJson.Default.CollectionReceipt)),
        _ => Task.FromResult(CliUsage.Write())
    };

    private static int Migrate(WorkspaceCatalog catalog, CancellationToken ct)
    {
        catalog.UpgradeCollection(ct);
        return Write(new MigrateProjection(3), WorkspaceRetentionJson.Default.MigrateProjection);
    }

    private static async Task<int> InspectAsync(WorkspaceCatalog catalog, CollectionObservationOptions options,
        bool showCandidates,
        ResourceIdentity? focus, CancellationToken ct) =>
        Write(await WorkspaceCollectionService.InspectAsync(catalog, options, showCandidates, focus, ct),
            WorkspaceCollectionJson.Default.CollectionInspection);

    private static async Task<int> PlanAsync(WorkspaceCatalog catalog, CollectionObservationOptions options,
        string destination, Guid operation, CancellationToken ct)
    {
        CollectionPublication result =
            await WorkspaceCollectionService.PlanAsync(catalog, options, destination, operation, ct);
        _ = Write(result, WorkspaceCollectionJson.Default.CollectionPublication);
        return result.Readiness == CollectionReadiness.Ready ? 0 : 1;
    }

    private static async Task<int> ShowAsync(string path, CancellationToken ct) =>
        Write(await WorkspaceCollectionService.ShowAsync(path, ct), WorkspaceCollectionJson.Default.CollectionReview);

    private static async Task<int> ApproveAsync(WorkspaceCatalog catalog, string path, string sha, Guid operation,
        PrincipalId principal,
        CancellationToken ct) =>
        Write(await WorkspaceCollectionService.ApproveAsync(catalog, path, sha, operation, principal, ct),
            WorkspaceCollectionJson.Default.CollectionReceipt);

    private static int Status(WorkspaceCatalog catalog, WorkspaceId id, string sha) =>
        Write(WorkspaceCollectionService.Status(catalog, id, sha), WorkspaceCollectionJson.Default.CollectionReview);

    private static async Task<int> VerifyAsync(WorkspaceCatalog catalog, string path, CancellationToken ct)
    {
        CollectionValidation result = await WorkspaceCollectionService.VerifyAsync(catalog, path, ct);
        _ = Write(result, WorkspaceCollectionJson.Default.CollectionValidation);
        return result.State == CollectionValidationState.Valid ? 0 : 1;
    }

    private static WorkspaceId Workspace(string id) => new(WorkspaceIdentity.Parse(id));

    private static CollectionObservationOptions Parse(string workspace, string[] args)
    {
        bool offline = false;
        int resources = 10_000;
        int references = 40_000;
        long bytes = 256L * 1024 * 1024;
        int candidates = CollectionPlan.MaximumCandidates;
        StorageDomainId? domain = null;
        ResourceKind? family = null;
        List<WorkspaceId> workspaces = [Workspace(workspace)];
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--offline":
                    offline = true;
                    break;
                case "--workspace" when i + 1 < args.Length:
                    workspaces.Add(Workspace(args[++i]));
                    break;
                case "--domain" when i + 1 < args.Length && domain is null:
                    domain = new(WorkspaceIdentity.Parse(args[++i]));
                    break;
                case "--family" when i + 1 < args.Length && family is null:
                    family = WorkspaceGraphCommand.ParseKind(args[++i]);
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
                case "--max-candidates" when i + 1 < args.Length:
                    candidates = int.Parse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new ArgumentException("Unknown collection option: " + args[i], nameof(args));
            }
        }

        return offline && candidates is >= 1 and <= CollectionPlan.MaximumCandidates
            ? new(new([.. workspaces.OrderBy(static id => id.Value)], domain, family),
                new(resources, references, MaxReadBytes: bytes), candidates)
            : throw new ArgumentException("Collection observation requires --offline and a valid candidate budget.",
                nameof(args));
    }

    private static int Write<T>(T value, JsonTypeInfo<T> type)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, type));
        return 0;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CollectionCapabilities))]
[JsonSerializable(typeof(CollectionInspection))]
[JsonSerializable(typeof(CollectionPublication))]
[JsonSerializable(typeof(CollectionReceipt))]
[JsonSerializable(typeof(CollectionReview))]
[JsonSerializable(typeof(CollectionValidation))]
internal sealed partial class WorkspaceCollectionJson : JsonSerializerContext;