using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

internal static class FuzzRunDocuments
{
    internal static string StorePath(string run) =>
        CampaignEvidenceDocuments.RunStorePath(run);

    internal static string BlobPath(string run, string digest) =>
        CampaignEvidenceDocuments.BlobPath(StorePath(run), new(digest));

    internal static Task<DocumentDescriptor> PublishDefinitionAsync(string run, FuzzDefinition definition,
        Action<string>? pathGuard, CancellationToken ct) =>
        PublishAsync(run, definition.Encode(), DocumentCodec.FuzzDefinitionCapnp, "definition", pathGuard, ct);

    internal static Task<DocumentDescriptor> PublishCorpusAsync(string run, IReadOnlyDictionary<string, string> entries,
        Action<string>? pathGuard, CancellationToken ct, string reference = "corpus") =>
        PublishAsync(run, FuzzCorpusInventory.Encode(entries), DocumentCodec.FuzzCorpusCapnp, reference, pathGuard, ct);

    internal static Task<DocumentDescriptor> PublishResultAsync(string run, FuzzRunReport report,
        Action<string>? pathGuard,
        CancellationToken ct) => PublishAsync(run, FuzzNativeResult.Encode(report), DocumentCodec.FuzzResultCapnp,
        "result", pathGuard, ct);

    private static Task<DocumentDescriptor> PublishAsync(string run, byte[] frame, DocumentCodec codec,
        string reference, Action<string>? pathGuard, CancellationToken ct) =>
        CampaignEvidenceDocuments.PublishAsync(StorePath(run), frame, codec, reference, pathGuard, ct);

    private static Task<TResult> ReadAsync<TResult>(string run, string reference, DocumentCodec codec,
        string id, string blob, DocumentInspection<TResult> decode, Action<string>? pathGuard, CancellationToken ct) =>
        CampaignEvidenceDocuments.ReadAsync(StorePath(run), reference, CampaignDocumentBinding.Parse(id, blob, codec),
            decode, pathGuard, ct);

    internal static async Task<FuzzRunReport> ReadResultAsync(string run, CampaignTerminalEvidence terminal,
        Action<string>? pathGuard, CancellationToken ct)
    {
        if (terminal.Campaign != "fuzz" || terminal.Report != "report.json" ||
            terminal.ResultDocumentId is not { } id || terminal.ResultBlobId is not { } blob)
        {
            throw new InvalidDataException("Missing native fuzz result binding.");
        }

        FuzzRunReport report = await ReadAsync(run, "result", DocumentCodec.FuzzResultCapnp, id, blob,
            FuzzNativeResult.Decode, pathGuard, ct);
        if (report.StartedAt != terminal.StartedAt || report.FinishedAt != terminal.FinishedAt ||
            report.Status != terminal.Status ||
            report.NativeEvidenceVersion != (terminal.TrialJournal is null ? 1 : 2) ||
            (report.Status == "succeeded" && terminal.FinalCorpusDocumentId is null))
        {
            throw new InvalidDataException("Native fuzz result differs from terminal evidence.");
        }

        if (terminal.DefinitionDocumentId is { } definitionId && terminal.DefinitionBlobId is { } definitionBlob)
        {
            FuzzDefinition definition = await ReadAsync(run, "definition", DocumentCodec.FuzzDefinitionCapnp,
                definitionId, definitionBlob, FuzzDefinition.Decode, pathGuard, ct);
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
        report.IndexedCorpus = terminal.IsIndexedFuzzCorpus;
        return report;
    }

    internal static Task<IReadOnlyDictionary<string, string>> ReadCorpusAsync(string run, string id, string blob,
        Action<string>? pathGuard, CancellationToken ct, string reference = "corpus") =>
        ReadAsync(run, reference, DocumentCodec.FuzzCorpusCapnp, id, blob,
            bytes => FuzzCorpusInventory.Decode(bytes, blob), pathGuard, ct);
}