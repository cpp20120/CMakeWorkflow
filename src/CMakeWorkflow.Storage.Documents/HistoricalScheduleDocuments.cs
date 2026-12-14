using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Storage.Documents;

internal static class HistoricalScheduleDocuments
{
    private static string Store(string run) =>
        Path.Combine(DirectoryIdentity.CanonicalExistingDirectory(run, allowMissing: true), "historical.documents");

    internal static string BlobPath(string run, string digest) =>
        CampaignEvidenceDocuments.BlobPath(Store(run), new(digest));

    internal static async Task<OrderedCommandJournal.HistoricalScheduleReference> PublishAsync(string run,
        HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        DocumentDescriptor descriptor = await CampaignEvidenceDocuments.PublishAsync(Store(run), schedule.Encode(),
            DocumentCodec.HistoricalScheduleCapnp, "schedule", null, ct);
        return new(descriptor.Id.Value, descriptor.Blob.Value, schedule.PublicSha256);
    }

    internal static async Task<HistoricalScheduleEvidence> ReadAsync(string run,
        OrderedCommandJournal.HistoricalScheduleReference binding, Action<string>? guard, CancellationToken ct)
    {
        HistoricalScheduleEvidence schedule = await CampaignEvidenceDocuments.ReadAsync(Store(run), "schedule",
            CampaignDocumentBinding.Parse(binding.Document, binding.Blob, DocumentCodec.HistoricalScheduleCapnp),
            HistoricalScheduleEvidence.Decode, guard, ct);
        return schedule.PublicSha256 == binding.PublicSha256
            ? schedule
            : throw new InvalidDataException("Historical schedule identity mismatch.");
    }
}