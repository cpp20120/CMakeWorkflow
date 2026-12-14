using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Storage.Documents;

// The terminal/journal owns these identities. The catalog reference is a retention
// root, not permission to substitute a different document of the same kind.
internal readonly record struct CampaignDocumentBinding(DocumentId Document, BlobId Blob, DocumentCodec Codec)
{
    internal static CampaignDocumentBinding Parse(string document, string blob, DocumentCodec codec)
    {
        return !ArtifactStoreFiles.IsCanonicalHex(document, 64) || !ArtifactStoreFiles.IsCanonicalHex(blob, 64)
            ? throw new InvalidDataException("Invalid campaign document binding.")
            : new(new(document), new(blob), codec);
    }

    internal bool Matches(DocumentDescriptor descriptor) =>
        descriptor.Id == Document && descriptor.Blob == Blob && descriptor.Codec == Codec;
}

// Shared mechanics only: each domain still owns its typed schema, semantic codec,
// admission and terminal validation. Never fall back to a public JSON projection.
internal static class CampaignEvidenceDocuments
{
    internal static string RunStorePath(string run) =>
        Path.Combine(DirectoryIdentity.CanonicalExistingDirectory(run, allowMissing: true),
            CampaignTerminalEvidence.DirectoryName, "documents");

    // Non-fuzz campaigns can reuse an output directory. Their immutable roots must
    // be scoped to the particular journal, not to the mutable report filename.
    internal static string TrialStorePath(string run, string trialJournal)
    {
        return !Guid.TryParseExact(trialJournal, "N", out Guid id) || id == Guid.Empty ||
               id.ToString("N") != trialJournal
            ? throw new InvalidDataException("Invalid campaign trial journal identity.")
            : Path.Combine(DirectoryIdentity.CanonicalExistingDirectory(run, allowMissing: true),
                CampaignTerminalEvidence.DirectoryName,
                trialJournal, "documents");
    }

    internal static string BlobPath(string storePath, BlobId blob) => Path.Combine(storePath, "blobs", blob.Value);

    internal static async Task<DocumentDescriptor> PublishAsync(string storePath, byte[] frame, DocumentCodec codec,
        string reference, Action<string>? guard, CancellationToken ct)
    {
        guard?.Invoke(storePath);
        DocumentStore store = IsWeakMemory(codec)
            ? await DocumentStore.InitializeWeakMemoryStoreAsync(storePath, ct)
            : IsQueueMutation(codec)
                ? await DocumentStore.InitializeQueueMutationStoreAsync(storePath, ct)
                : IsMutation(codec)
                    ? await DocumentStore.InitializeMutationStoreAsync(storePath, ct)
                    : await DocumentStore.InitializeCampaignStoreAsync(storePath, ct);
        return await store.PublishCampaignEvidenceAsync(frame, codec, reference, ct);
    }

    internal static async Task<TResult> ReadAsync<TResult>(string storePath, string reference,
        CampaignDocumentBinding binding, DocumentInspection<TResult> decode, Action<string>? guard,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(decode);
        guard?.Invoke(storePath);
        guard?.Invoke(BlobPath(storePath, binding.Blob));
        DocumentStore store = Open(storePath, binding.Codec);
        DocumentDescriptor? retained = await store.ResolveReferenceAsync(reference, ct);
        if (retained is null || !binding.Matches(retained))
        {
            throw new InvalidDataException("Campaign document does not match its retained binding.");
        }

        using DocumentSession session = await store.OpenAsync(retained.Id, ct: ct);
        return session.Descriptor == retained
            ? session.InspectStoredBytes(decode)
            : throw new InvalidDataException("Campaign document descriptor changed while opening.");
    }

    internal static async Task<DocumentDescriptor?> ResolveAsync(string storePath, string reference,
        DocumentCodec codec,
        Action<string>? guard, CancellationToken ct)
    {
        guard?.Invoke(storePath);
        DocumentDescriptor? descriptor = await Open(storePath, codec).ResolveReferenceAsync(reference, ct);
        return descriptor is not null && descriptor.Codec != codec
            ? throw new InvalidDataException("Campaign reference has an unexpected document codec.")
            : descriptor;
    }

    private static DocumentStore Open(string path, DocumentCodec codec) =>
        IsWeakMemory(codec) ? DocumentStore.OpenExistingWeakMemoryStore(path)
        : IsQueueMutation(codec) ? DocumentStore.OpenExistingQueueMutationStore(path)
        : IsMutation(codec) ? DocumentStore.OpenExistingMutationStore(path)
        : DocumentStore.OpenExistingCampaignStore(path);

    private static bool IsMutation(DocumentCodec codec) =>
        codec is DocumentCodec.MutationDefinitionCapnp or DocumentCodec.MutationResultCapnp;

    private static bool IsQueueMutation(DocumentCodec codec) =>
        codec is DocumentCodec.QueueMutationDefinitionCapnp or DocumentCodec.QueueMutationResultCapnp;

    private static bool IsWeakMemory(DocumentCodec codec) =>
        codec is DocumentCodec.WeakMemoryDefinitionCapnp or DocumentCodec.WeakMemoryResultCapnp;
}