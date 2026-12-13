using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Storage.Documents;

public sealed partial class DocumentStore
{
    internal const string HistoricalSealReference = "measurement-seal";

    internal static Task<DocumentStore> InitializeHistoricalAuthorityStoreAsync(string root, CancellationToken ct) =>
        InitializeAsync(root, Catalog.HistoricalAuthorityVersion, null, indexedActions: false, ct);

    internal static DocumentStore OpenHistoricalAuthorityStore(string root, Action<StoreFault>? fault,
        Action<string>? guard = null) =>
        new(root, Catalog.HistoricalAuthorityVersion, fault, historicalReadGuard: guard);

    private void RequireHistoricalReferenceAccess(int role)
    {
        if (catalogVersion == Catalog.HistoricalAuthorityVersion && role == 1)
        {
            throw new InvalidOperationException("Historical authority references require typed publication.");
        }
    }

    private void RequireHistoricalAuthority()
    {
        if (catalogVersion != Catalog.HistoricalAuthorityVersion)
        {
            throw new InvalidDataException("Historical authority requires document catalog v11.");
        }
    }

    internal Task<DocumentDescriptor> PublishHistoricalScheduleAsync(byte[] frame, CancellationToken ct) =>
        PublishNumericalLeasedAsync(
            WorkflowDocuments.ImportCampaignEvidence(frame, DocumentCodec.HistoricalScheduleCapnp),
            [HistoricalNumericalStore.ScheduleReference], ct);

    internal Task<DocumentDescriptor>
        PublishHistoricalBatchAsync(HistoricalNumericalBatch batch, CancellationToken ct) =>
        PublishNumericalLeasedAsync(
            WorkflowDocuments.ImportCampaignEvidence(batch.Encode(), DocumentCodec.HistoricalNumericalCapnp),
            [.. batch.Observations.Select(row => HistoricalNumericalStore.Key(row.Ordinal))], ct);

    private async Task<DocumentDescriptor> PublishNumericalLeasedAsync(EncodedDocument document,
        IReadOnlyList<string> references, CancellationToken ct)
    {
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        if (catalogVersion == Catalog.HistoricalAuthorityVersion &&
            document.Descriptor.Codec == DocumentCodec.HistoricalScheduleCapnp &&
            catalog.Resolve(1, HistoricalNumericalStore.ScheduleReference) is { } existingSchedule)
        {
            await VerifyHistoricalIdentityAsync(existingSchedule, document, ct).ConfigureAwait(false);
            return existingSchedule;
        }

        if (catalogVersion == Catalog.HistoricalAuthorityVersion &&
            document.Descriptor.Codec == DocumentCodec.HistoricalNumericalCapnp &&
            catalog.Resolve(1, HistoricalAdmissionReference) is null)
        {
            throw new InvalidDataException("A native historical batch requires a committed admission.");
        }

        if (catalogVersion == Catalog.HistoricalAuthorityVersion &&
            document.Descriptor.Codec == DocumentCodec.HistoricalNumericalCapnp &&
            catalog.Resolve(1, HistoricalSealReference) is not null)
        {
            if (references.Any(name => catalog.Resolve(1, name) != document.Descriptor))
            {
                throw new InvalidDataException(
                    "Cannot publish a different batch after historical measurements are sealed.");
            }

            // An identical retry is a read of committed evidence. A missing
            // sealed blob is corruption and must not be repaired by a retry.
            _ = await ReadHistoricalFrameAsync(document.Descriptor, DocumentCodec.HistoricalNumericalCapnp, ct)
                .ConfigureAwait(false);
            return document.Descriptor;
        }

        return await PublishLeasedAsync(catalog, document, ct, immutableReferences: references).ConfigureAwait(false);
    }

    internal async Task<DocumentDescriptor> SealHistoricalAsync(OrderedCommandJournal journal,
        OrderedCommandJournal.HistoricalScheduleReference admitted, DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        RequireHistoricalAuthority();
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        DocumentDescriptor? retained = catalog.Resolve(1, HistoricalSealReference);
        // An offline migration retry can rebuild its isolated staged journal
        // from the approved legacy backup after the seal has already committed.
        // Freeze that copy again, then verify the exact retained seal below.
        (EncodedDocument seal, _) = await InspectHistoricalMeasurementsAsync(catalog, journal, admitted,
            scheduleDocument,
            schedule, freeze: retained is null || journal.IsStagedHistoricalMigration, ct).ConfigureAwait(false);
        if (retained is not null)
        {
            await VerifyHistoricalIdentityAsync(retained, seal, ct).ConfigureAwait(false);
            return retained;
        }

        return await PublishLeasedAsync(catalog, seal, ct, HistoricalSealReference, immutableReference: true)
            .ConfigureAwait(false);
    }

    internal async Task<DocumentDescriptor?> VerifyHistoricalSealAsync(OrderedCommandJournal journal,
        OrderedCommandJournal.HistoricalScheduleReference admitted, DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        RequireHistoricalAuthority();
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        DocumentDescriptor? retained = catalog.Resolve(1, HistoricalSealReference);
        if (retained is not null)
        {
            _ = await VerifyHistoricalSealLeasedAsync(catalog, retained, journal, admitted, scheduleDocument, schedule,
                    ct)
                .ConfigureAwait(false);
        }

        return retained;
    }

    private async Task<OrderedCommandJournal.HistoricalEvidence> VerifyHistoricalSealLeasedAsync(Catalog catalog,
        DocumentDescriptor retained, OrderedCommandJournal journal,
        OrderedCommandJournal.HistoricalScheduleReference admitted, DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        (EncodedDocument seal, OrderedCommandJournal.HistoricalEvidence evidence) =
            await InspectHistoricalMeasurementsAsync(catalog, journal, admitted, scheduleDocument,
                schedule, freeze: false, ct).ConfigureAwait(false);
        await VerifyHistoricalIdentityAsync(retained, seal, ct).ConfigureAwait(false);
        return evidence;
    }

    private async Task<(EncodedDocument Seal, OrderedCommandJournal.HistoricalEvidence Journal)>
        InspectHistoricalMeasurementsAsync(Catalog catalog, OrderedCommandJournal journal,
            OrderedCommandJournal.HistoricalScheduleReference admitted, DocumentDescriptor scheduleDocument,
            HistoricalScheduleEvidence schedule, bool freeze, CancellationToken ct)
    {
        if (catalog.Resolve(1, HistoricalNumericalStore.ScheduleReference) != scheduleDocument)
        {
            throw new InvalidDataException("Historical numerical schedule reference changed.");
        }

        byte[] scheduleFrame =
            await ReadHistoricalFrameAsync(scheduleDocument, DocumentCodec.HistoricalScheduleCapnp, ct)
                .ConfigureAwait(false);
        if (!scheduleFrame.AsSpan().SequenceEqual(schedule.Encode()))
        {
            throw new InvalidDataException("Historical numerical schedule differs from admission.");
        }

        int count = schedule.Entries.Count;
        List<(string Name, DocumentId Id)> references = catalog.HistoricalOrdinalPage("", count + 1);
        if (references.Count != count)
        {
            throw new InvalidDataException("Cannot seal an incomplete or inconsistent historical measurement set.");
        }

        int[] ordinalBatches = new int[count];
        HistoricalNumericalObservation[] observations = new HistoricalNumericalObservation[count];
        List<HistoricalSealedBatch> batches = [];
        Dictionary<DocumentId, int> batchIndices = [];
        for (int ordinal = 0; ordinal < count; ordinal++)
        {
            ct.ThrowIfCancellationRequested();
            (string name, DocumentId id) = references[ordinal];
            if (name != HistoricalNumericalStore.Key(ordinal))
            {
                throw new InvalidDataException("Historical measurement set has invalid ordinal references.");
            }

            if (!batchIndices.TryGetValue(id, out int index))
            {
                index = batches.Count;
                batchIndices.Add(id, index);
                batches.Add(await VerifyHistoricalBatchAsync(catalog, id, references, observations, scheduleDocument,
                    schedule, ct).ConfigureAwait(false));
            }

            ordinalBatches[ordinal] = index;
            if (observations[ordinal] is null)
            {
                throw new InvalidDataException("A historical ordinal references a batch without its observation.");
            }
        }

        OrderedCommandJournal.HistoricalEvidence evidence = await journal
            .VerifyHistoricalAsync(admitted, schedule, observations, freeze, ct, historicalReadGuard)
            .ConfigureAwait(false);
        HistoricalMeasurementSeal seal = new(scheduleDocument.Id.Value, scheduleDocument.Blob.Value,
            schedule.MeasurementSetSha256, evidence.Digest, batches, ordinalBatches);
        return (WorkflowDocuments.ImportCampaignEvidence(seal.Encode(), DocumentCodec.HistoricalSealCapnp), evidence);
    }

    private async Task<HistoricalSealedBatch> VerifyHistoricalBatchAsync(Catalog catalog, DocumentId id,
        List<(string Name, DocumentId Id)> references, HistoricalNumericalObservation[] observations,
        DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        DocumentDescriptor descriptor = catalog.Find(id)
                                        ?? throw new InvalidDataException(
                                            "Missing retained historical batch descriptor.");
        byte[] frame = await ReadHistoricalFrameAsync(descriptor, DocumentCodec.HistoricalNumericalCapnp, ct)
            .ConfigureAwait(false);
        HistoricalNumericalBatch batch = HistoricalNumericalBatch.Decode(frame);
        if (batch.ScheduleDocument != scheduleDocument.Id.Value || batch.ScheduleBlob != scheduleDocument.Blob.Value)
        {
            throw new InvalidDataException("Historical numerical batch belongs to another schedule.");
        }

        foreach (HistoricalNumericalObservation observation in batch.Observations)
        {
            observation.ValidateAgainst(schedule);
            int ordinal = observation.Ordinal;
            if (references[ordinal].Id != id || observations[ordinal] is not null)
            {
                throw new InvalidDataException("Historical batch disagrees with its ordinal references.");
            }

            observations[ordinal] = observation;
        }

        return new(descriptor.Id.Value, descriptor.Blob.Value, descriptor.Canonical!.Value.Value,
            descriptor.StoredLength);
    }

    private async Task VerifyHistoricalIdentityAsync(DocumentDescriptor retained, EncodedDocument expected,
        CancellationToken ct)
    {
        if (retained != expected.Descriptor)
        {
            throw new InvalidDataException("Historical evidence differs from its retained identity.");
        }

        _ = await ReadHistoricalFrameAsync(retained, expected.Descriptor.Codec, ct).ConfigureAwait(false);
    }

    private async Task<byte[]> ReadHistoricalFrameAsync(DocumentDescriptor descriptor, DocumentCodec codec,
        CancellationToken ct)
    {
        if (descriptor.Codec != codec || descriptor.SchemaVersion != 1)
        {
            throw new InvalidDataException("Unexpected retained historical evidence codec or schema.");
        }

        string path = BlobPath(descriptor.Blob);
        historicalReadGuard?.Invoke(path);
        CheckPath(path);
        await using FileStream blob = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (blob.Length != descriptor.StoredLength)
        {
            throw new InvalidDataException("Historical evidence has a different stored length.");
        }

        byte[] frame = new byte[(int)descriptor.StoredLength];
        await blob.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
        return DocumentDescriptor.Hash(frame) == descriptor.Blob.Value &&
               CapnpWire.HashCanonical(CapnpWire.Unframe(frame)) == descriptor.Canonical?.Value
            ? frame
            : throw new InvalidDataException("Historical evidence differs from its blob or canonical digest.");
    }
}