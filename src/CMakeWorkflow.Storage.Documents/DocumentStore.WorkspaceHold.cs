using CMakeWorkflow.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents;

public sealed partial class DocumentStore
{
    internal const string WorkspaceHoldPrefix = "cmwf-retention/";

    internal static async Task<WorkspaceHoldStore> OpenWorkspaceHoldAsync(string path, int version,
        CancellationToken ct)
    {
        DocumentStore store = new(path, version);
        ArtifactStoreFiles.StoreLease lease = await store.AcquireAsync(false, ct).ConfigureAwait(false);
        try
        {
            return new(lease, store);
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void RequireUnreservedPin(int role, string name)
    {
        if (role == 2 && name.StartsWith(WorkspaceHoldPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("This pin belongs to Workspace retention authority.");
        }
    }

    internal sealed class WorkspaceHoldStore(ArtifactStoreFiles.StoreLease lease, DocumentStore store) : IDisposable
    {
        private readonly Catalog catalog = store.OpenCatalog();
        private readonly CasBlobVerification verification = new(store.files);

        internal async Task EnsureAsync(string name, DocumentId id, CancellationToken ct)
        {
            DocumentDescriptor document = catalog.Find(id) ??
                                          throw new KeyNotFoundException("The retention target document is absent.");
            await verification.VerifyAsync(document.Blob.Value, document.StoredLength, ct).ConfigureAwait(false);
            if (!Exists(name, id))
            {
                ct.ThrowIfCancellationRequested();
                catalog.Retain(2, name, id);
            }

            if (!Exists(name, id))
            {
                throw new InvalidDataException("The native Workspace hold did not commit.");
            }
        }

        internal void Release(string name, DocumentId id, CancellationToken ct)
        {
            if (Exists(name, id))
            {
                using SqliteTransaction tx = catalog.Begin();
                _ = catalog.Release(2, name, tx);
                ct.ThrowIfCancellationRequested();
                tx.Commit();
            }
        }

        private bool Exists(string name, DocumentId id)
        {
            if (!name.StartsWith(WorkspaceHoldPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The native Workspace hold name is outside its authority.");
            }

            DocumentDescriptor? existing = catalog.Resolve(2, name);
            return existing switch
            {
                null => false,
                { Id: var document } when document == id => true,
                _ => throw new InvalidDataException("The native pin name already binds different evidence.")
            };
        }

        public void Dispose()
        {
            catalog.Dispose();
            lease.Dispose();
        }
    }
}