using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Commands;

internal static class WorkspaceCommand
{
    internal static Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        string catalog = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_WORKSPACE_CATALOG") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "CMakeWorkflow.Workspaces");
        if (args is ["--catalog", string directory, .. string[] rest])
        {
            catalog = directory;
            args = rest;
        }
        if (args is [.. string[] command, "--json"])
        {
            args = command;
        }
        WorkspaceCatalog authority = new(catalog, static (boundary, token) => RecoveryFaults.HitAsync(boundary, null, token));
        return args switch
        {
            ["create", string name, "--tenant", string tenant, "--owner", string owner, "--operation", string operation] =>
                CreateAsync(authority, name, tenant, owner, operation, ct),
            ["graph" or "ownership" or "retention", ..] => WorkspaceGraphCommand.ExecuteAsync(authority, args, ct),
            ["gc", .. string[] collection] => WorkspaceCollectionCommand.ExecuteAsync(authority, collection, ct),
            ["archive" or "restore" or "retirement" or "lifecycle", ..] => WorkspaceLifecycleCommand.ExecuteAsync(authority, args, ct),
            ["list"] => Task.FromResult(Write(new WorkspaceListProjection(1, [.. authority.List().Select(Project)]),
                WorkspaceJson.Default.WorkspaceListProjection)),
            ["inspect", string id] => Task.FromResult(Write(Project(authority.Inspect(Workspace(id))), WorkspaceJson.Default.WorkspaceProjection)),
            ["storage", "list", string id] => Task.FromResult(Write(new WorkspaceStorageProjection(1, id,
                [.. authority.ListStorage(Workspace(id)).Select(Project)]), WorkspaceJson.Default.WorkspaceStorageProjection)),
            ["storage", "probe", string kind, string path, "--offline"] => Task.FromResult(Probe(kind, path)),
            ["storage", "register", .. string[] register, "--offline"] => RegisterAsync(authority, register, ct),
            ["adopt", "plan", string id, string deployment, string plan, "--operation", string operation, "--offline"] =>
                PlanAsync(authority, Workspace(id), deployment, plan, WorkspaceIdentity.Parse(operation), ct),
            ["adopt", "apply", string plan, "--plan-sha", string approval, "--offline"] => ApplyAsync(authority, plan, approval, ct),
            ["verify", string id] => VerifyAsync(authority, Workspace(id), ct),
            _ => Task.FromResult(CliUsage.Write())
        };
    }

    private static async Task<int> CreateAsync(WorkspaceCatalog catalog, string name, string tenant, string owner, string operation,
        CancellationToken ct) => Write(Project(await catalog.CreateAsync(WorkspaceIdentity.Parse(operation), new(WorkspaceIdentity.Parse(tenant)),
            new(WorkspaceIdentity.Parse(owner)), name, ct)), WorkspaceJson.Default.WorkspaceMutationProjection);

    private static int Probe(string kind, string path)
    {
        WorkspaceStorageKind storage = ParseEnum<WorkspaceStorageKind>(kind);
        string location = WorkspaceStorageProbe.Canonical(path);
        (string schema, WorkspaceStorageCapabilities capabilities) = WorkspaceStorageProbe.Observe(storage, location);
        return Write(new WorkspaceProbeProjection(1, storage.ToString(), location, schema, capabilities.ToString()), WorkspaceJson.Default.WorkspaceProbeProjection);
    }

    private static async Task<int> RegisterAsync(WorkspaceCatalog catalog, string[] args, CancellationToken ct)
    {
        if (args is not [string id, string revision, string bindingId, string domainId, string kind, string path, string schema,
            string capabilities, string tenant, string owner, string mode, string operation, .. string[] contract] || contract.Length > 1)
        {
            return CliUsage.Write();
        }
        WorkspaceStorageDomain domain = new(new(WorkspaceIdentity.Parse(domainId)), ParseEnum<WorkspaceStorageKind>(kind), path, schema,
            ParseEnum<WorkspaceStorageCapabilities>(capabilities), new(WorkspaceIdentity.Parse(tenant)), new(WorkspaceIdentity.Parse(owner)),
            ParseEnum<WorkspaceStorageMode>(mode), contract.Length == 1 ? contract[0] : null);
        WorkspaceMutationResult result = await catalog.RegisterAsync(WorkspaceIdentity.Parse(operation), Workspace(id),
            new(long.Parse(revision, NumberStyles.None, CultureInfo.InvariantCulture)), new(WorkspaceIdentity.Parse(bindingId)), domain, ct);
        return Write(Project(result), WorkspaceJson.Default.WorkspaceMutationProjection);
    }

    private static Task<int> PlanAsync(WorkspaceCatalog catalog, WorkspaceId id, string deployment, string planPath, Guid operation,
        CancellationToken ct)
    {
        WorkspaceDescriptor current = catalog.Inspect(id);
        Guid catalogId = catalog.CatalogIdentity();
        string target = WorkspaceStorageProbe.Canonical(planPath);
        return WorkspaceStorageProbe.Overlaps(catalog.DirectoryPath, target)
            ? throw new InvalidDataException("Adoption plan must be outside the Workspace catalog.")
            : WorkflowDeploymentCommand.InspectWorkspaceAdoptionAsync(deployment, catalog.DirectoryPath, target,
            async (manifest, bindings) =>
            {
                ushort epoch = ushort.Parse(manifest.LedgerFormat.AsSpan("binary-".Length), NumberStyles.None, CultureInfo.InvariantCulture);
                WorkspaceAdoptionPlan plan = new(operation, id, current.Revision, catalogId, manifest.Workspace, manifest.WorkspaceId,
                    epoch, WorkspaceIdentity.Digest(manifest.Encode()), bindings);
                byte[] frame = WorkspaceWire.Encode(plan);
                string stage = target + "." + Guid.NewGuid().ToString("N") + ".stage";
                try
                {
                    await DurableByteWriter.WriteAsync(stage, frame, ct);
                    DurableByteWriter.PublishNewFile(stage, target);
                }
                finally
                {
                    File.Delete(stage);
                    File.Delete(stage + ".tmp");
                }
                return Write(new WorkspacePlanProjection(1, WorkspaceIdentity.Encode(plan.Catalog), Format(id), current.Revision.Value,
                    WorkspaceIdentity.Encode(plan.Operation), plan.Deployment, plan.LegacyId, plan.Epoch, target, WorkspaceIdentity.Digest(frame),
                    plan.Fingerprint, [.. manifest.ExternalRoots.Select(static root => root.Path)], [.. plan.Bindings.Select(Project)]),
                    WorkspaceJson.Default.WorkspacePlanProjection);
            }, ct);
    }

    private static async Task<int> ApplyAsync(WorkspaceCatalog catalog, string planPath, string approval, CancellationToken ct)
    {
        string path = WorkspaceStorageProbe.Canonical(planPath);
        await using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 16 or > WorkspaceWire.MaximumBytes)
        {
            throw new InvalidDataException("Workspace adoption plan size is out of bounds.");
        }
        byte[] frame = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(frame, ct);
        if (WorkspaceIdentity.RequireDigest(approval) != WorkspaceIdentity.Digest(frame) ||
            WorkspaceWire.Decode(frame) is not WorkspaceAdoptionPlan plan)
        {
            throw new InvalidDataException("Workspace adoption requires the SHA-256 of the approved canonical plan.");
        }
        if (catalog.CatalogIdentity(recover: true) != plan.Catalog)
        {
            throw new InvalidOperationException("Adoption plan belongs to a different Workspace catalog.");
        }
        WorkspaceMutationResult result = await catalog.FindMutationAsync(plan.Operation, approval, WorkspaceMutationKind.Adopt, ct) ??
            await WorkflowDeploymentCommand.InspectWorkspaceAdoptionAsync(plan.Deployment, catalog.DirectoryPath, path,
                (manifest, bindings) => manifest.WorkspaceId != plan.LegacyId ||
                    manifest.LedgerFormat != FormattableString.Invariant($"binary-{plan.Epoch}") ||
                    WorkspaceIdentity.Digest(manifest.Encode()) != plan.Fingerprint || !SamePlacement(plan.Bindings, bindings)
                        ? throw new InvalidOperationException("Workspace adoption plan is stale. Inspect and plan the stopped deployment again.")
                        : catalog.CommitAdoptionAsync(plan, frame, ct), ct);
        return Write(Project(result), WorkspaceJson.Default.WorkspaceMutationProjection);
    }

    private static bool SamePlacement(ImmutableArray<AdoptionBinding> approved, ImmutableArray<AdoptionBinding> observed) =>
        approved.Length == observed.Length && approved.Zip(observed).All(static pair => pair.First ==
            pair.Second with { Id = pair.First.Id, Domain = pair.First.Domain });

    private static async Task<int> VerifyAsync(WorkspaceCatalog catalog, WorkspaceId workspace, CancellationToken ct)
    {
        await catalog.VerifyAsync(workspace, ct);
        return Write(new WorkspaceVerificationProjection(1, Format(workspace), true), WorkspaceJson.Default.WorkspaceVerificationProjection);
    }

    private static T ParseEnum<T>(string value) where T : struct, Enum =>
        Enum.TryParse(value, ignoreCase: true, out T parsed)
            ? parsed : throw new ArgumentException("Unknown Workspace option: " + value, nameof(value));

    private static WorkspaceId Workspace(string id) => new(WorkspaceIdentity.Parse(id));
    private static string Format(WorkspaceId id) => WorkspaceIdentity.Encode(id.Value);

    private static WorkspaceProjection Project(WorkspaceDescriptor descriptor) => new(1, Format(descriptor.Id),
        WorkspaceIdentity.Encode(descriptor.Tenant.Value), WorkspaceIdentity.Encode(descriptor.Owner.Value), descriptor.Name, descriptor.Revision.Value);

    private static WorkspaceMutationProjection Project(WorkspaceMutationResult result) => new(1, Project(result.Descriptor),
        WorkspaceIdentity.Encode(result.Receipt.Operation), result.Receipt.Kind.ToString(), result.Receipt.IntentSha256,
        result.Receipt.DescriptorDocument.Value, result.Receipt.PlanDocument?.Value, result.ReceiptDocument.Value);

    private static WorkspaceBindingProjection Project(WorkspaceStorageBinding binding) => new(WorkspaceIdentity.Encode(binding.Id.Value),
        WorkspaceIdentity.Encode(binding.Domain.Id.Value), binding.Domain.Kind.ToString(), binding.Domain.Location, binding.Domain.Schema,
        binding.Domain.Capabilities.ToString(), binding.Domain.Mode.ToString(), WorkspaceIdentity.Encode(binding.Domain.Tenant.Value),
        WorkspaceIdentity.Encode(binding.Domain.Authority.Value), binding.Domain.ShareContract);

    private static WorkspacePlanBindingProjection Project(AdoptionBinding binding) => new(WorkspaceIdentity.Encode(binding.Id.Value),
        WorkspaceIdentity.Encode(binding.Domain.Value), binding.Kind.ToString(), binding.Location, binding.Schema,
        binding.Capabilities.ToString(), nameof(WorkspaceStorageMode.Dedicated));

    private static int Write<T>(T value, JsonTypeInfo<T> type)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, type));
        return 0;
    }
}

internal sealed record WorkspaceProjection(int SchemaVersion, string Id, string Tenant, string Owner, string Name, long Revision);
internal sealed record WorkspaceListProjection(int SchemaVersion, WorkspaceProjection[] Workspaces);
internal sealed record WorkspaceMutationProjection(int SchemaVersion, WorkspaceProjection Workspace, string Operation, string Kind,
    string IntentSha256, string DescriptorDocument, string? PlanDocument, string ReceiptDocument);
internal sealed record WorkspacePlanProjection(int SchemaVersion, string Catalog, string Workspace, long ExpectedRevision, string Operation,
    string Deployment, string LegacyExecutionId, int LedgerEpoch, string Plan, string PlanSha256, string InventorySha256,
    string[] ObservedExternalRoots, WorkspacePlanBindingProjection[] Bindings);
internal sealed record WorkspacePlanBindingProjection(string Id, string Domain, string Kind, string Location, string Schema,
    string Capabilities, string Mode);
internal sealed record WorkspaceBindingProjection(string Id, string Domain, string Kind, string Location, string Schema, string Capabilities,
    string Mode, string Tenant, string Authority, string? ShareContract);
internal sealed record WorkspaceStorageProjection(int SchemaVersion, string Workspace, WorkspaceBindingProjection[] Bindings);
internal sealed record WorkspaceProbeProjection(int SchemaVersion, string Kind, string Location, string Schema, string Capabilities);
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
