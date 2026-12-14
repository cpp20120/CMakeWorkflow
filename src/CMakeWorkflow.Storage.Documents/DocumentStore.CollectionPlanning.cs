using System.Collections.Immutable;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents;

public sealed partial class DocumentStore
{
    // Called under the same exclusive deployment lease used by offline graph inventory.
    internal static ImmutableArray<CollectionUnit> ObserveCollectionUnits(WorkspaceStorageDomain domain,
        IReadOnlySet<ResourceIdentity> verified, int limit, CancellationToken ct)
    {
        DocumentStore store = new(domain.Location, Catalog.WorkflowVersion);
        ArtifactStoreFiles files = store.files;
        RequireCollectionNamespace(domain, files);
        WorkspaceStorageProbe.RequireQuiescentDatabase(store.database);
        using Catalog catalog = new(store.database, Catalog.WorkflowVersion, graphReadOnly: true);
        if (catalog.GraphEquivalence(ct).Any())
        {
            throw new NotSupportedException("Migration equivalence requires a separate collection contract.");
        }

        Dictionary<string, List<ResourceIdentity>> descriptors = new(StringComparer.Ordinal);
        int descriptorCount = 0;
        foreach (DocumentDescriptor descriptor in catalog.GraphDocuments(ct))
        {
            if (++descriptorCount > verified.Count)
            {
                throw new GraphLimitException("Native descriptor inventory exceeds the verified graph.");
            }

            ResourceIdentity id = new(domain.Id, ResourceKind.Document, descriptor.Id.Value);
            if (!verified.Contains(id))
            {
                throw new InvalidDataException("A native descriptor is outside the verified graph.");
            }

            if (!descriptors.TryGetValue(descriptor.Blob.Value, out List<ResourceIdentity>? group))
            {
                group = [];
                descriptors.Add(descriptor.Blob.Value, group);
            }

            group.Add(id);
        }

        ImmutableArray<CollectionUnit>.Builder units = ImmutableArray.CreateBuilder<CollectionUnit>();
        foreach (string path in Directory.EnumerateFiles(WorkspaceStorageProbe.Canonical(files.Blobs)))
        {
            ct.ThrowIfCancellationRequested();
            ResourceIdentity blob = new(domain.Id, ResourceKind.Blob, Path.GetFileName(path));
            if (!verified.Contains(blob) || units.Count == limit)
            {
                throw new GraphLimitException("Native blob inventory exceeds the verified graph or candidate budget.");
            }

            _ = WorkspaceStorageProbe.Canonical(path);
            _ = descriptors.Remove(blob.NativeId, out List<ResourceIdentity>? members);
            units.Add(new(blob, members is null ? [] : [.. members.Order(ResourceGraphResolver.IdentityOrder)],
                new FileInfo(path).Length, !IsUnleased(path)));
        }

        int observed = units.Count + descriptorCount;
        return descriptors.Count == 0 && observed == verified.Count
            ? units.ToImmutable()
            : throw new InvalidDataException("Native descriptor and blob inventory differs from the verified graph.");
    }

    private static void RequireCollectionNamespace(WorkspaceStorageDomain domain, ArtifactStoreFiles files)
    {
        string marker = WorkspaceStorageProbe.Canonical(Path.Combine(files.Root, ".cas-format"));
        const string standalone = "cmakeworkflow-artifact-cas-v2";
        if (!CollectionPlanner.Supports(domain) || new FileInfo(marker).Length != standalone.Length ||
            File.ReadAllText(marker) != standalone ||
            File.Exists(WorkspaceStorageProbe.Canonical(marker + ".tmp")) || HasEntries(files.Actions) ||
            HasEntries(files.Operations) || HasEntries(files.Staging))
        {
            throw new NotSupportedException(
                "The standalone Document Store collector contract does not cover this namespace.");
        }

        static bool HasEntries(string path) =>
            Directory.EnumerateFileSystemEntries(WorkspaceStorageProbe.Canonical(path)).Any();
    }
}