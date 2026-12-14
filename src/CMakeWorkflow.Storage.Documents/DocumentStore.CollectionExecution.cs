using System.Collections.Immutable;
using System.Security.Cryptography;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents;

public sealed partial class DocumentStore
{
    internal static void RecoverCollectionNativeJournal(WorkspaceStorageDomain domain)
    {
        DocumentStore store = OpenExistingProductionStore(domain.Location);
        RequireCollectionNamespace(domain, store.files);
        string database = WorkspaceStorageProbe.Canonical(store.database);
        if (Path.Exists(WorkspaceStorageProbe.Canonical(database + "-wal")) ||
            Path.Exists(WorkspaceStorageProbe.Canonical(database + "-shm")))
        {
            using Catalog catalog = new(database, Catalog.WorkflowVersion);
            catalog.CheckpointCollection();
        }

        WorkspaceStorageProbe.RequireQuiescentDatabase(database);
    }

    internal static async Task PruneCollectionUnitAsync(WorkspaceStorageDomain domain, CollectionUnit unit,
        bool reconciledDescriptors,
        Func<string, CancellationToken, Task> fault)
    {
        DocumentStore store = OpenExistingProductionStore(domain.Location);
        RequireCollectionNamespace(domain, store.files);
        WorkspaceStorageProbe.RequireQuiescentDatabase(store.database);
        string path = WorkspaceStorageProbe.Canonical(store.files.Blob(unit.Blob.NativeId));
        await VerifyCollectionBlobAsync(path, unit).ConfigureAwait(false);
        using Catalog catalog = new(store.database, Catalog.WorkflowVersion);
        ImmutableArray<DocumentId> actual = catalog.CollectionBlobDocuments(unit.Blob.NativeId);
        IEnumerable<ResourceIdentity> expected = reconciledDescriptors ? [] : unit.Descriptors;
        if (catalog.GraphEquivalence(CancellationToken.None).Any() ||
            catalog.CollectionBlobRetained(unit.Blob.NativeId) ||
            !actual.Select(static id => id.Value).SequenceEqual(expected.Select(static id => id.NativeId)))
        {
            throw new InvalidDataException("A native descriptor, reference, pin or equivalence changed.");
        }

        // An empty exact membership can also be the committed descriptor transaction of an interrupted unit.
        // The execution's graph proof and persisted domain fences must already have established that state.
        if (!actual.IsEmpty)
        {
            await fault("before-prune", CancellationToken.None).ConfigureAwait(false);
            using SqliteTransaction tx = catalog.Begin();
            if (catalog.Prune(unit.Blob.NativeId, tx) != actual.Length)
            {
                throw new InvalidDataException("Native pruning disagrees with the verified descriptor set.");
            }

            await fault("before-prune-commit", CancellationToken.None).ConfigureAwait(false);
            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            await fault("after-prune-commit", CancellationToken.None).ConfigureAwait(false);
            if (!catalog.CollectionBlobDocuments(unit.Blob.NativeId).IsEmpty)
            {
                throw new InvalidDataException("Native descriptors survived collection pruning.");
            }
        }
    }

    internal static async Task ReclaimCollectionBlobAsync(WorkspaceStorageDomain domain, CollectionUnit unit,
        bool reconciledMissing,
        Func<string, CancellationToken, Task> fault)
    {
        DocumentStore store = OpenExistingProductionStore(domain.Location);
        RequireCollectionNamespace(domain, store.files);
        WorkspaceStorageProbe.RequireQuiescentDatabase(store.database);
        string path = WorkspaceStorageProbe.Canonical(store.files.Blob(unit.Blob.NativeId));
        using (Catalog catalog = new(store.database, Catalog.WorkflowVersion, graphReadOnly: true))
        {
            if (!catalog.CollectionBlobDocuments(unit.Blob.NativeId).IsEmpty ||
                catalog.CollectionBlobRetained(unit.Blob.NativeId) ||
                catalog.GraphEquivalence(CancellationToken.None).Any())
            {
                throw new InvalidDataException("A native consumer still protects the blob.");
            }
        }

        if (reconciledMissing)
        {
            if (Path.Exists(path))
            {
                throw new InvalidDataException(
                    "A completed physical effect no longer matches the observed native state.");
            }

            DurableByteWriter.SyncDeploymentDirectory(store.files.Blobs);
            return;
        }

        await VerifyCollectionBlobAsync(path, unit).ConfigureAwait(false);
        await fault("before-reclaim", CancellationToken.None).ConfigureAwait(false);
        File.Delete(path);
        await fault("after-reclaim", CancellationToken.None).ConfigureAwait(false);
        if (Path.Exists(path))
        {
            throw new IOException("The approved physical blob was not reclaimed.");
        }

        DurableByteWriter.SyncDeploymentDirectory(store.files.Blobs);
    }

    private static async Task VerifyCollectionBlobAsync(string path, CollectionUnit unit)
    {
        DeploymentStorageFile.RequireRegular(path);
        if (new FileInfo(path).Length != unit.ByteLength || !IsUnleased(path))
        {
            throw new IOException("The approved physical blob changed or has an active reader.");
        }

        // Cooperative readers take the deployment lease before opening a blob. The exclusive
        // deployment fence stays held across this handle check, hashing, pruning and removal.
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.None);
        string actual =
            Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, CancellationToken.None).ConfigureAwait(false));
        if (actual != unit.Blob.NativeId || stream.Length != unit.ByteLength)
        {
            throw new InvalidDataException("The approved physical blob digest or length changed.");
        }
    }
}

internal sealed partial class Catalog
{
    internal ImmutableArray<DocumentId> CollectionBlobDocuments(string blob)
    {
        using SqliteCommand command = Command("SELECT id FROM documents WHERE blob=$blob ORDER BY id;", null,
            ("$blob", blob));
        using SqliteDataReader row = command.ExecuteReader();
        ImmutableArray<DocumentId>.Builder ids = ImmutableArray.CreateBuilder<DocumentId>();
        while (row.Read())
        {
            ids.Add(new(WorkspaceIdentity.RequireDigest(row.GetString(0))));
        }

        return ids.ToImmutable();
    }

    internal bool CollectionBlobRetained(string blob) => Exists("""
                                                                SELECT 1 FROM retention JOIN documents ON documents.id=retention.document WHERE documents.blob=$blob LIMIT 1;
                                                                """, ("$blob", blob));

    internal void CheckpointCollection()
    {
        using SqliteCommand command = Command("PRAGMA wal_checkpoint(TRUNCATE);");
        using SqliteDataReader result = command.ExecuteReader();
        if (!result.Read() || result.GetInt32(0) != 0)
        {
            throw new IOException("Native collection journal remains busy.");
        }
    }
}