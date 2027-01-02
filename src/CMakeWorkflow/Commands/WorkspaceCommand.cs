using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Commands;

internal sealed class WorkspaceCommand(NodeWorkspaceCommand node, DotNetWorkspaceCommand dotnet, EcosystemProviders providers)
{
    internal Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        string? catalog = null;
        if (args is ["--catalog", string directory, .. string[] rest])
        {
            catalog = directory;
            args = rest;
        }

        if (args is [.. string[] command, "--json"])
        {
            args = command;
        }

        WorkspaceCatalog authority = OpenAuthority(catalog);
        return args switch
        {
            [
                    "create", string name, "--tenant", string tenant, "--owner", string owner, "--operation",
                    string operation
                ] =>
                CreateAsync(authority, name, tenant, owner, operation, ct),
            ["graph" or "ownership" or "retention", ..] => WorkspaceGraphCommand.ExecuteAsync(authority, args, ct),
            ["gc", .. string[] collection] => WorkspaceCollectionCommand.ExecuteAsync(authority, collection, ct),
            ["archive" or "restore" or "retirement" or "lifecycle", ..] => WorkspaceLifecycleCommand.ExecuteAsync(
                authority, args, ct),
            ["projects", .. string[] projects] => ProjectsAsync(authority, projects, ct),
            ["list"] => Task.FromResult(Write(new WorkspaceListProjection(1, [.. authority.List().Select(Project)]),
                WorkspaceJson.Default.WorkspaceListProjection)),
            ["inspect", string id] => Task.FromResult(Write(Project(authority.Inspect(Workspace(id))),
                WorkspaceJson.Default.WorkspaceProjection)),
            ["storage", "list", string id] => Task.FromResult(Write(new WorkspaceStorageProjection(1, id,
                    [.. authority.ListStorage(Workspace(id)).Select(Project)]),
                WorkspaceJson.Default.WorkspaceStorageProjection)),
            ["storage", "probe", string kind, string path, "--offline"] => Task.FromResult(Probe(kind, path)),
            ["storage", "register", .. string[] register, "--offline"] => RegisterAsync(authority, register, ct),
            [
                    "adopt", "plan", string id, string deployment, string plan, "--operation", string operation,
                    "--offline"
                ] =>
                PlanAsync(authority, Workspace(id), deployment, plan, WorkspaceIdentity.Parse(operation), ct),
            ["adopt", "apply", string plan, "--plan-sha", string approval, "--offline"] => ApplyAsync(authority, plan,
                approval, ct),
            ["verify", string id] => VerifyAsync(authority, Workspace(id), ct),
            _ => Task.FromResult(CliUsage.Write())
        };
    }

    private Task<int> ProjectsAsync(WorkspaceCatalog catalog, string[] args, CancellationToken ct)
    {
        if (args is not [string id, string root, .. string[] tail])
        {
            return Task.FromResult(CliUsage.Write());
        }

        EcosystemWorkspace scope = NodeWorkspaceCommand.Scope(catalog, id, root);
        return tail switch
        {
            [] => Task.FromResult(Write(providers.Discover(scope, ct), WorkspaceDiscoveryJson.Default.EcosystemDiscovery)),
            ["node", .. string[] options] => node.ProjectsAsync(scope, options, ct),
            ["dotnet", .. string[] options] => dotnet.ProjectsAsync(catalog, id, scope, options, ct),
            _ => Task.FromResult(CliUsage.Write())
        };
    }

    internal static WorkspaceCatalog OpenAuthority(string? directory)
    {
        string catalog = directory ?? Environment.GetEnvironmentVariable("CMAKEWORKFLOW_WORKSPACE_CATALOG") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "CMakeWorkflow.Workspaces");
        return new(catalog, static (boundary, token) => RecoveryFaults.HitAsync(boundary, null, token));
    }

    private static async Task<int> CreateAsync(WorkspaceCatalog catalog, string name, string tenant, string owner,
        string operation,
        CancellationToken ct) => Write(Project(await catalog.CreateAsync(WorkspaceIdentity.Parse(operation),
        new(WorkspaceIdentity.Parse(tenant)),
        new(WorkspaceIdentity.Parse(owner)), name, ct)), WorkspaceJson.Default.WorkspaceMutationProjection);

    private static int Probe(string kind, string path)
    {
        WorkspaceStorageKind storage = ParseEnum<WorkspaceStorageKind>(kind);
        string location = WorkspaceStorageProbe.Canonical(path);
        (string schema, WorkspaceStorageCapabilities capabilities) = WorkspaceStorageProbe.Observe(storage, location);
        return Write(new WorkspaceProbeProjection(1, storage.ToString(), location, schema, capabilities.ToString()),
            WorkspaceJson.Default.WorkspaceProbeProjection);
    }

    private static async Task<int> RegisterAsync(WorkspaceCatalog catalog, string[] args, CancellationToken ct)
    {
        if (args is not
            [
                string id, string revision, string bindingId, string domainId, string kind, string path, string schema,
                string capabilities, string tenant, string owner, string mode, string operation, .. string[] contract
            ] || contract.Length > 1)
        {
            return CliUsage.Write();
        }

        WorkspaceStorageDomain domain = new(new(WorkspaceIdentity.Parse(domainId)),
            ParseEnum<WorkspaceStorageKind>(kind), path, schema,
            ParseEnum<WorkspaceStorageCapabilities>(capabilities), new(WorkspaceIdentity.Parse(tenant)),
            new(WorkspaceIdentity.Parse(owner)),
            ParseEnum<WorkspaceStorageMode>(mode), contract.Length == 1 ? contract[0] : null);
        WorkspaceMutationResult result = await catalog.RegisterAsync(WorkspaceIdentity.Parse(operation), Workspace(id),
            new(long.Parse(revision, NumberStyles.None, CultureInfo.InvariantCulture)),
            new(WorkspaceIdentity.Parse(bindingId)), domain, ct);
        return Write(Project(result), WorkspaceJson.Default.WorkspaceMutationProjection);
    }

    private static async Task<int> PlanAsync(WorkspaceCatalog catalog, WorkspaceId id, string deployment,
        string planPath, Guid operation,
        CancellationToken ct)
    {
        AdoptionReview reviewed =
            await WorkspaceAdoptionService.PlanAsync(catalog, id, deployment, planPath, operation, ct);
        WorkspaceAdoptionPlan plan = reviewed.Plan;
        return Write(new WorkspacePlanProjection(1, WorkspaceIdentity.Encode(plan.Catalog), Format(id),
                plan.ExpectedRevision.Value,
                WorkspaceIdentity.Encode(plan.Operation), plan.Deployment, plan.LegacyId, plan.Epoch, reviewed.Path,
                reviewed.Sha256,
                plan.Fingerprint, [.. reviewed.ExternalRoots], [.. plan.Bindings.Select(Project)]),
            WorkspaceJson.Default.WorkspacePlanProjection);
    }

    private static async Task<int> ApplyAsync(WorkspaceCatalog catalog, string planPath, string approval,
        CancellationToken ct) =>
        Write(Project(await WorkspaceAdoptionService.ApplyAsync(catalog, planPath, approval, ct)),
            WorkspaceJson.Default.WorkspaceMutationProjection);

    private static async Task<int> VerifyAsync(WorkspaceCatalog catalog, WorkspaceId workspace, CancellationToken ct)
    {
        await catalog.VerifyAsync(workspace, ct);
        return Write(new WorkspaceVerificationProjection(1, Format(workspace), true),
            WorkspaceJson.Default.WorkspaceVerificationProjection);
    }

    private static T ParseEnum<T>(string value) where T : struct, Enum =>
        Enum.TryParse(value, ignoreCase: true, out T parsed)
            ? parsed
            : throw new ArgumentException("Unknown Workspace option: " + value, nameof(value));

    private static WorkspaceId Workspace(string id) => new(WorkspaceIdentity.Parse(id));
    private static string Format(WorkspaceId id) => WorkspaceIdentity.Encode(id.Value);

    private static WorkspaceProjection Project(WorkspaceDescriptor descriptor) => new(1, Format(descriptor.Id),
        WorkspaceIdentity.Encode(descriptor.Tenant.Value), WorkspaceIdentity.Encode(descriptor.Owner.Value),
        descriptor.Name, descriptor.Revision.Value);

    private static WorkspaceMutationProjection Project(WorkspaceMutationResult result) => new(1,
        Project(result.Descriptor),
        WorkspaceIdentity.Encode(result.Receipt.Operation), result.Receipt.Kind.ToString(), result.Receipt.IntentSha256,
        result.Receipt.DescriptorDocument.Value, result.Receipt.PlanDocument?.Value, result.ReceiptDocument.Value);

    private static WorkspaceBindingProjection Project(WorkspaceStorageBinding binding) => new(
        WorkspaceIdentity.Encode(binding.Id.Value),
        WorkspaceIdentity.Encode(binding.Domain.Id.Value), binding.Domain.Kind.ToString(), binding.Domain.Location,
        binding.Domain.Schema,
        binding.Domain.Capabilities.ToString(), binding.Domain.Mode.ToString(),
        WorkspaceIdentity.Encode(binding.Domain.Tenant.Value),
        WorkspaceIdentity.Encode(binding.Domain.Authority.Value), binding.Domain.ShareContract);

    private static WorkspacePlanBindingProjection Project(AdoptionBinding binding) => new(
        WorkspaceIdentity.Encode(binding.Id.Value),
        WorkspaceIdentity.Encode(binding.Domain.Value), binding.Kind.ToString(), binding.Location, binding.Schema,
        binding.Capabilities.ToString(), nameof(WorkspaceStorageMode.Dedicated));

    private static int Write<T>(T value, JsonTypeInfo<T> type)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, type));
        return 0;
    }
}

internal sealed record WorkspaceProjection(
    int SchemaVersion,
    string Id,
    string Tenant,
    string Owner,
    string Name,
    long Revision);

internal sealed record WorkspaceListProjection(int SchemaVersion, WorkspaceProjection[] Workspaces);

internal sealed record WorkspaceMutationProjection(
    int SchemaVersion,
    WorkspaceProjection Workspace,
    string Operation,
    string Kind,
    string IntentSha256,
    string DescriptorDocument,
    string? PlanDocument,
    string ReceiptDocument);

internal sealed record WorkspacePlanProjection(
    int SchemaVersion,
    string Catalog,
    string Workspace,
    long ExpectedRevision,
    string Operation,
    string Deployment,
    string LegacyExecutionId,
    int LedgerEpoch,
    string Plan,
    string PlanSha256,
    string InventorySha256,
    string[] ObservedExternalRoots,
    WorkspacePlanBindingProjection[] Bindings);

internal sealed record WorkspacePlanBindingProjection(
    string Id,
    string Domain,
    string Kind,
    string Location,
    string Schema,
    string Capabilities,
    string Mode);

internal sealed record WorkspaceBindingProjection(
    string Id,
    string Domain,
    string Kind,
    string Location,
    string Schema,
    string Capabilities,
    string Mode,
    string Tenant,
    string Authority,
    string? ShareContract);

internal sealed record WorkspaceStorageProjection(
    int SchemaVersion,
    string Workspace,
    WorkspaceBindingProjection[] Bindings);

internal sealed record WorkspaceProbeProjection(
    int SchemaVersion,
    string Kind,
    string Location,
    string Schema,
    string Capabilities);

internal sealed record WorkspaceVerificationProjection(int SchemaVersion, string Workspace, bool Verified);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(WorkspaceProjection))]
[JsonSerializable(typeof(WorkspaceListProjection))]
[JsonSerializable(typeof(WorkspaceMutationProjection))]
[JsonSerializable(typeof(WorkspacePlanProjection))]
[JsonSerializable(typeof(WorkspaceStorageProjection))]
[JsonSerializable(typeof(WorkspaceProbeProjection))]
[JsonSerializable(typeof(WorkspaceVerificationProjection))]
internal sealed partial class WorkspaceJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Metadata, WriteIndented = true)]
[JsonSerializable(typeof(EcosystemDiscovery))]
internal sealed partial class WorkspaceDiscoveryJson : JsonSerializerContext;
