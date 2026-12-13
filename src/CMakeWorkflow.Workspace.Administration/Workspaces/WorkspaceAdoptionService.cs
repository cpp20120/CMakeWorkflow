using System.Collections.Immutable;
using System.Globalization;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Developer.Workspaces;

internal sealed record AdoptionReview(
    WorkspaceAdoptionPlan Plan,
    string Path,
    string Sha256,
    ImmutableArray<string> ExternalRoots);

internal static class WorkspaceAdoptionService
{
    internal static Task<AdoptionReview> PlanAsync(WorkspaceCatalog catalog, WorkspaceId id, string deployment,
        string planPath, Guid operation,
        CancellationToken ct)
    {
        WorkspaceDescriptor current = catalog.Inspect(id);
        Guid catalogId = catalog.CatalogIdentity();
        string target = WorkspaceStorageProbe.Canonical(planPath);
        return WorkspaceStorageProbe.Overlaps(catalog.DirectoryPath, target)
            ? throw new InvalidDataException("Adoption plan must be outside the Workspace catalog.")
            : DeploymentMaintenance.InspectWorkspaceAdoptionAsync(deployment, catalog.DirectoryPath, target,
                async (manifest, bindings) =>
                {
                    ushort epoch = ushort.Parse(manifest.LedgerFormat.AsSpan("binary-".Length), NumberStyles.None,
                        CultureInfo.InvariantCulture);
                    WorkspaceAdoptionPlan plan = new(operation, id, current.Revision, catalogId, manifest.Workspace,
                        manifest.WorkspaceId,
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

                    return new AdoptionReview(plan, target, WorkspaceIdentity.Digest(frame),
                        [.. manifest.ExternalRoots.Select(static root => root.Path)]);
                }, ct);
    }

    internal static async Task<WorkspaceMutationResult> ApplyAsync(WorkspaceCatalog catalog, string planPath,
        string approval, CancellationToken ct)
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

        WorkspaceMutationResult result =
            await catalog.FindMutationAsync(plan.Operation, approval, WorkspaceMutationKind.Adopt, ct) ??
            await DeploymentMaintenance.InspectWorkspaceAdoptionAsync(plan.Deployment, catalog.DirectoryPath, path,
                (manifest, bindings) => manifest.WorkspaceId != plan.LegacyId ||
                                        manifest.LedgerFormat != FormattableString.Invariant($"binary-{plan.Epoch}") ||
                                        WorkspaceIdentity.Digest(manifest.Encode()) != plan.Fingerprint ||
                                        !SamePlacement(plan.Bindings, bindings)
                    ? throw new InvalidOperationException(
                        "Workspace adoption plan is stale. Inspect and plan the stopped deployment again.")
                    : catalog.CommitAdoptionAsync(plan, frame, ct), ct);
        return result;
    }

    private static bool SamePlacement(ImmutableArray<AdoptionBinding> approved,
        ImmutableArray<AdoptionBinding> observed) =>
        approved.Length == observed.Length && approved.Zip(observed).All(static pair => pair.First ==
            pair.Second with { Id = pair.First.Id, Domain = pair.First.Domain });
}