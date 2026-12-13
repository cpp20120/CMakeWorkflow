using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Storage.Documents;

public sealed partial class DocumentStore
{
    internal static Task<DocumentStore> InitializeHistoricalSeriesAsync(string root, CancellationToken ct) =>
        InitializeAsync(root, Catalog.HistoricalSeriesVersion, null, indexedActions: false, ct);

    internal static DocumentStore OpenHistoricalSeries(string root, Action<string>? guard) =>
        new(root, Catalog.HistoricalSeriesVersion, historicalReadGuard: guard);

    internal Task<DocumentDescriptor> PublishHistoricalSeriesAsync(byte[] frame, DocumentCodec codec,
        string reference, CancellationToken ct) =>
        catalogVersion == Catalog.HistoricalSeriesVersion
            ? PublishAsync(WorkflowDocuments.ImportCampaignEvidence(frame, codec), ct, reference,
                immutableReference: true)
            : throw new InvalidOperationException(
                "Historical series evidence requires its own document catalog version.");

    internal async Task<(DocumentDescriptor Descriptor, T Value)?> ReadHistoricalSeriesAsync<T>(string reference,
        DocumentCodec codec, DocumentInspection<T> decode, CancellationToken ct)
    {
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        return catalog.Resolve(1, reference) is { } descriptor
            ? (descriptor, decode(await ReadHistoricalFrameAsync(descriptor, codec, ct).ConfigureAwait(false)))
            : null;
    }
}