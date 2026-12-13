using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Storage.Documents;

public sealed partial class DocumentStore
{
    internal static async Task VerifyLifecycleEvidenceAsync(WorkspaceLifecycleEvidence evidence, string path,
        CancellationToken ct)
    {
        DeploymentStorageFile.RequireRegular(path);
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != evidence.Length || stream.Length is < 8 or > MaximumStoredDocumentBytes)
        {
            throw new InvalidDataException("Workspace evidence size changed.");
        }

        byte[] frame = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
        DocumentDescriptor descriptor = WorkflowDocuments.ImportWorkspaceEvidence(frame).Descriptor;
        if (descriptor.Id.Value != evidence.Document || descriptor.Blob.Value != evidence.Blob)
        {
            throw new InvalidDataException("Workspace evidence bytes changed.");
        }
    }

    internal static async Task VerifyLifecyclePayloadAsync(WorkspaceStorageDomain domain, string path,
        CancellationToken ct)
    {
        DocumentStore store = OpenExistingProductionStore(path);
        RequireCollectionNamespace(domain, store.files);
        WorkspaceStorageProbe.RequireQuiescentDatabase(store.database);
        using Catalog catalog = new(store.database, Catalog.WorkflowVersion, graphReadOnly: true);
        HashSet<DocumentId> documents = [];
        foreach (DocumentDescriptor descriptor in catalog.GraphDocuments(ct))
        {
            string blob = WorkspaceStorageProbe.Canonical(store.files.Blob(descriptor.Blob.Value));
            DeploymentStorageFile.RequireRegular(blob);
            await using FileStream stream = new(blob, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != descriptor.StoredLength || stream.Length > MaximumStoredDocumentBytes)
            {
                throw new InvalidDataException("Archived document length disagrees with its descriptor.");
            }

            byte[] frame = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
            _ = WorkflowDocuments.Verify(frame, descriptor, VerificationMode.Full);
            _ = documents.Add(descriptor.Id);
        }

        if (catalog.GraphRetention(ct).Any(hold => !documents.Contains(hold.Target)) ||
            catalog.GraphEquivalence(ct).Any())
        {
            throw new InvalidDataException("Archived document retention or migration metadata is unsupported.");
        }
    }
}