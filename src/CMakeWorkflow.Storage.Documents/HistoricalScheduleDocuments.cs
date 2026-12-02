using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;

namespace CMakeWorkflow.Storage.Documents;

internal static class HistoricalScheduleDocuments
{
    private static string Store(string run) => Path.Combine(BuildTreeOwnership.CanonicalPath(run), "historical.documents");

    internal static string BlobPath(string run, string digest) => Path.Combine(Store(run), "blobs", new BlobId(digest).Value);

    internal static async Task<OrderedCommandJournal.HistoricalScheduleReference> PublishAsync(string run,
        HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        DocumentStore store = await DocumentStore.InitializeCampaignStoreAsync(Store(run), ct);
        DocumentDescriptor descriptor = await store.PublishCampaignEvidenceAsync(schedule.Encode(),
            DocumentCodec.HistoricalScheduleCapnp, "schedule", ct);
        return new(descriptor.Id.Value, descriptor.Blob.Value, schedule.PublicSha256);
    }

    internal static async Task<HistoricalScheduleEvidence> ReadAsync(string run,
        OrderedCommandJournal.HistoricalScheduleReference binding, Action<string>? guard, CancellationToken ct)
    {
        string path = Store(run);
        guard?.Invoke(path);
        guard?.Invoke(BlobPath(run, binding.Blob));
        DocumentStore store = DocumentStore.OpenExistingCampaignStore(path);
        DocumentDescriptor? retained = await store.ResolveReferenceAsync("schedule", ct);
        if (retained is null || retained.Id.Value != binding.Document || retained.Blob.Value != binding.Blob ||
            retained.Codec != DocumentCodec.HistoricalScheduleCapnp)
        {
            throw new InvalidDataException("Historical schedule differs from the retained reference.");
        }

        using DocumentSession session = await store.OpenAsync(retained.Id, verification: VerificationMode.StoredBytes, ct: ct);
        HistoricalScheduleEvidence schedule = session.InspectStoredBytes(HistoricalScheduleEvidence.Decode);
        return session.Descriptor == retained && schedule.PublicSha256 == binding.PublicSha256
            ? schedule : throw new InvalidDataException("Historical schedule identity mismatch.");
    }
}
