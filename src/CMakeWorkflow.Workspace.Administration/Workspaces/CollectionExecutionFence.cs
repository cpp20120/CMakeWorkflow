using System.Collections.Immutable;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Developer.Workspaces;

// The existing deployment maintenance checkpoint fences cooperative writers, including older
// binaries. Restore only accepts its own matching manifest and cannot consume this evidence.
internal sealed class CollectionExecutionFence
{
    private readonly ImmutableSortedSet<string> paths;
    private readonly ImmutableArray<CollectionPlanBinding> bindings;
    private readonly byte[] frame;
    private readonly string stagingSuffix;

    internal CollectionExecutionFence(CollectionExecutionRecord execution)
    {
        HashSet<StorageDomainId> domains = [.. execution.Plan.Effects.Select(static effect => effect.Unit.Blob.Domain)];
        bindings = [.. execution.Plan.Bindings.Where(binding => domains.Contains(binding.Domain))];
        paths = bindings.Select(static binding => binding.Location).ToImmutableSortedSet(StringComparer.Ordinal);
        stagingSuffix = ".collection-" + execution.IntentSha256;
        frame = CollectionExecutionWire.Encode(execution.IntentSha256,
            new(0, CollectionUnitProgress.Pending, CollectionExecutionState.Admitted));
    }

    internal ReadOnlyMemory<byte> At(string path) => paths.Contains(path) ? frame : ReadOnlyMemory<byte>.Empty;

    internal bool Covers(GraphInspectionScope? scope) => scope is not null && bindings.All(approved =>
        scope.Bindings.Any(binding =>
            binding.Id.Value == approved.Id && binding.Domain.Id == approved.Domain &&
            binding.Domain.Location == approved.Location));

    internal bool AllInstalled() => paths.All(path => Owns(DeploymentStorageLease.Checkpoint(path)));

    internal void RecoverNativeJournals(IEnumerable<WorkspaceStorageDomain> domains)
    {
        foreach (WorkspaceStorageDomain domain in domains)
        {
            if (bindings.Any(binding => binding.Domain == domain.Id && binding.Location == domain.Location) &&
                Owns(DeploymentStorageLease.Checkpoint(domain.Location)))
            {
                DocumentStore.RecoverCollectionNativeJournal(domain);
            }
        }
    }

    internal async Task InstallAsync(CancellationToken ct)
    {
        foreach (string path in paths)
        {
            string checkpoint = WorkspaceStorageProbe.Canonical(DeploymentStorageLease.Checkpoint(path));
            DeploymentStorageLease.RequireAvailable(path, frame);
            if (!Owns(checkpoint))
            {
                string staging = WorkspaceStorageProbe.Canonical(checkpoint + stagingSuffix);
                _ = WorkspaceStorageProbe.Canonical(staging + ".tmp");
                await DurableByteWriter.WriteAsync(staging, frame, ct);
                DurableByteWriter.PublishNewFile(staging, checkpoint);
            }
        }
    }

    internal void Clear()
    {
        foreach (string path in paths.Reverse())
        {
            string checkpoint = DeploymentStorageLease.Checkpoint(path);
            DeploymentStorageLease.RequireAvailable(path, frame);
            if (Owns(checkpoint))
            {
                File.Delete(checkpoint);
                DurableByteWriter.SyncDeploymentDirectory(Path.GetDirectoryName(checkpoint)!);
            }
        }
    }

    private bool Owns(string checkpoint) =>
        Path.Exists(checkpoint) && DeploymentStorageLease.CheckpointMatches(checkpoint, frame);
}