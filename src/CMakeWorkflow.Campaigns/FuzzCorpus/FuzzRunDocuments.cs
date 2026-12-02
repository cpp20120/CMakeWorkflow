using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

internal static class FuzzRunDocuments
{
    internal static string StorePath(string run) =>
        Path.Combine(BuildTreeOwnership.CanonicalPath(run), CampaignTerminalEvidence.DirectoryName, "documents");

    internal static string BlobPath(string run, string digest) => Path.Combine(StorePath(run), "blobs", new BlobId(digest).Value);

    internal static Task<DocumentDescriptor> PublishDefinitionAsync(string run, FuzzDefinition definition,
        Action<string>? pathGuard, CancellationToken ct) =>
        PublishAsync(run, definition.Encode(), DocumentCodec.FuzzDefinitionCapnp, "definition", pathGuard, ct);

    internal static Task<DocumentDescriptor> PublishCorpusAsync(string run, IReadOnlyDictionary<string, string> entries,
        Action<string>? pathGuard, CancellationToken ct) =>
        PublishAsync(run, FuzzCorpusInventory.Encode(entries), DocumentCodec.FuzzCorpusCapnp, "corpus", pathGuard, ct);

    internal static Task<DocumentDescriptor> PublishResultAsync(string run, FuzzRunReport report, Action<string>? pathGuard,
        CancellationToken ct) => PublishAsync(run, FuzzNativeResult.Encode(report), DocumentCodec.FuzzResultCapnp, "result", pathGuard, ct);

    private static async Task<DocumentDescriptor> PublishAsync(string run, byte[] frame, DocumentCodec codec,
        string reference, Action<string>? pathGuard, CancellationToken ct)
    {
        string path = StorePath(run);
        pathGuard?.Invoke(path);
        DocumentStore store = await DocumentStore.InitializeCampaignStoreAsync(path, ct);
        return await store.PublishCampaignEvidenceAsync(frame, codec, reference, ct);
    }

    private static async Task<DocumentSession> OpenAsync(string run, string reference, DocumentCodec codec,
        string id, string blob, Action<string>? pathGuard, CancellationToken ct)
    {
        string path = StorePath(run);
        pathGuard?.Invoke(path);
        pathGuard?.Invoke(BlobPath(run, blob));
        DocumentStore store = DocumentStore.OpenExistingCampaignStore(path);
        DocumentDescriptor? retained = await store.ResolveReferenceAsync(reference, ct);
        if (retained is null || retained.Id.Value != id || retained.Blob.Value != blob || retained.Codec != codec)
        {
            throw new InvalidDataException("Campaign document does not match its retained binding.");
        }

        DocumentSession session = await store.OpenAsync(retained.Id, ct: ct);
        if (session.Descriptor == retained)
        {
            return session;
        }

        session.Dispose();
        throw new InvalidDataException("Campaign document descriptor changed while opening.");
    }

    internal static async Task<FuzzRunReport> ReadResultAsync(string run, CampaignTerminalEvidence terminal,
        Action<string>? pathGuard, CancellationToken ct)
    {
        if (terminal.Campaign != "fuzz" || terminal.Report != "report.json" ||
            terminal.ResultDocumentId is not { } id || terminal.ResultBlobId is not { } blob)
        {
            throw new InvalidDataException("Missing native fuzz result binding.");
        }

        using DocumentSession result = await OpenAsync(run, "result", DocumentCodec.FuzzResultCapnp, id, blob, pathGuard, ct);
        FuzzRunReport report = result.InspectStoredBytes(FuzzNativeResult.Decode);
        if (report.StartedAt != terminal.StartedAt || report.FinishedAt != terminal.FinishedAt ||
            report.Status != terminal.Status || report.NativeEvidenceVersion != (terminal.TrialJournal is null ? 1 : 2) ||
            (report.Status == "succeeded" && terminal.FinalCorpusDocumentId is null))
        {
            throw new InvalidDataException("Native fuzz result differs from terminal evidence.");
        }
        if (terminal.DefinitionDocumentId is { } definitionId && terminal.DefinitionBlobId is { } definitionBlob)
        {
            using DocumentSession input = await OpenAsync(run, "definition", DocumentCodec.FuzzDefinitionCapnp,
                definitionId, definitionBlob, pathGuard, ct);
            FuzzDefinition definition = input.InspectStoredBytes(FuzzDefinition.Decode);
            if (report.BuildDirectory != definition.BuildDirectory || report.Layer != definition.Layer ||
                report.Backend != definition.Backend || report.Target != definition.Target ||
                report.SourceCorpus != definition.SourceCorpus || report.ReplayOnly != definition.ReplayOnly ||
                report.DurationSeconds != definition.DurationSeconds || report.MaxLength != definition.MaxLength ||
                report.InputTimeoutSeconds != definition.InputTimeoutSeconds)
            {
                throw new InvalidDataException("Fuzz result differs from the admitted definition.");
            }
        }

        report.NativeCorpusDocumentId = terminal.FinalCorpusDocumentId;
        report.NativeCorpusInventorySha256 = terminal.FinalCorpusInventorySha256;
        return report;
    }

    internal static async Task<IReadOnlyDictionary<string, string>> ReadCorpusAsync(string run, string id, string blob,
        Action<string>? pathGuard, CancellationToken ct)
    {
        using DocumentSession corpus = await OpenAsync(run, "corpus", DocumentCodec.FuzzCorpusCapnp, id, blob, pathGuard, ct);
        return corpus.InspectStoredBytes(bytes => FuzzCorpusInventory.Decode(bytes, blob));
    }
}
