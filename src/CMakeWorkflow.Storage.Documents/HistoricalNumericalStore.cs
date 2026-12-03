using System.Globalization;
using System.Runtime.CompilerServices;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;

namespace CMakeWorkflow.Storage.Documents;

// The ordered journal admits the schedule. This separate, version-fenced
// Document Store takes an immutable reference to the same schedule identity.
internal sealed class HistoricalNumericalStore(DocumentStore store, DocumentDescriptor binding,
    HistoricalScheduleEvidence schedule)
{
    private const string ScheduleReference = "schedule";
    private const string OrdinalPrefix = "numerical/";
    private const int PageSize = 128;

    internal HistoricalScheduleEvidence Schedule { get; } = schedule;

    internal static async Task<HistoricalNumericalStore> OpenAsync(string run, bool create,
        CancellationToken ct, Action<StoreFault>? fault = null)
    {
        run = BuildTreeOwnership.CanonicalPath(run);
        OrderedCommandJournal.HistoricalScheduleReference admitted = new OrderedCommandJournal(run).FindHistoricalSchedule()
            ?? throw new InvalidDataException("Historical numerical evidence requires a retained schedule.");
        string root = Path.Combine(run, "historical.numerical");
        DocumentStore documents;
        if (create)
        {
            HistoricalScheduleEvidence retained = await HistoricalScheduleDocuments.ReadAsync(run, admitted, null, ct).ConfigureAwait(false);
            documents = await DocumentStore.InitializeHistoricalNumericalStoreAsync(root, null, ct).ConfigureAwait(false);
            _ = await documents.PublishHistoricalNumericalAsync(retained.Encode(), DocumentCodec.HistoricalScheduleCapnp,
                [ScheduleReference], ct).ConfigureAwait(false);
        }
        // Install fault injection after bootstrap, so it only observes batch commits.
        documents = DocumentStore.OpenHistoricalNumericalStore(root, fault);
        DocumentDescriptor descriptor = await documents.ResolveReferenceAsync(ScheduleReference, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Historical numerical schedule reference is missing.");
        if (descriptor.Codec != DocumentCodec.HistoricalScheduleCapnp ||
            descriptor.Id.Value != admitted.Document || descriptor.Blob.Value != admitted.Blob)
        {
            throw new InvalidDataException("Historical numerical store differs from the admitted schedule.");
        }
        using DocumentSession session = await documents.OpenAsync(descriptor.Id, verification: VerificationMode.StoredBytes,
            ct: ct).ConfigureAwait(false);
        HistoricalScheduleEvidence opened = session.InspectStoredBytes(HistoricalScheduleEvidence.Decode);
        return opened.PublicSha256 == admitted.PublicSha256
            ? new(documents, descriptor, opened)
            : throw new InvalidDataException("Historical schedule projection identity differs from admission.");
    }

    internal Task<DocumentDescriptor> AppendAsync(IReadOnlyList<HistoricalNumericalObservation> observations, CancellationToken ct)
    {
        HistoricalNumericalObservation[] rows = [.. observations];
        HistoricalNumericalBatch batch = new(binding.Id.Value, binding.Blob.Value, rows);
        Validate(batch);
        return store.PublishHistoricalNumericalAsync(batch.Encode(), DocumentCodec.HistoricalNumericalCapnp,
            [.. rows.Select(row => Key(row.Ordinal))], ct);
    }

    internal async Task<HistoricalNumericalObservation?> FindAsync(int ordinal, string kind, CancellationToken ct)
    {
        if (ordinal < 0 || ordinal >= Schedule.Entries.Count || Schedule.Entries[ordinal].Kind != kind)
        {
            throw new ArgumentException("Measurement ordinal and kind must match the admitted schedule.", nameof(ordinal));
        }
        DocumentDescriptor? descriptor = await store.ResolveReferenceAsync(Key(ordinal), ct).ConfigureAwait(false);
        if (descriptor is null)
        {
            return null;
        }
        HistoricalNumericalBatch batch = await ReadBatchAsync(descriptor.Id, ct).ConfigureAwait(false);
        return At(batch, ordinal);
    }

    internal async IAsyncEnumerable<HistoricalNumericalObservation> ReadAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        string after = OrdinalPrefix;
        HistoricalNumericalBatch? last = null;
        DocumentId lastId = default;
        while (true)
        {
            List<(string Name, DocumentId Id)> page = await store.HistoricalOrdinalPageAsync(after, PageSize, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                yield break;
            }
            Dictionary<DocumentId, HistoricalNumericalBatch> batches = [];
            if (last is not null)
            {
                batches.Add(lastId, last);
            }
            foreach ((string name, DocumentId id) in page)
            {
                ct.ThrowIfCancellationRequested();
                if (name.Length != OrdinalPrefix.Length + 5 || !name.StartsWith(OrdinalPrefix, StringComparison.Ordinal) ||
                    !int.TryParse(name.AsSpan(OrdinalPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal) ||
                    ordinal >= Schedule.Entries.Count || name != Key(ordinal))
                {
                    throw new InvalidDataException("Invalid historical numerical ordinal reference.");
                }
                if (!batches.TryGetValue(id, out last))
                {
                    last = await ReadBatchAsync(id, ct).ConfigureAwait(false);
                    batches.Add(id, last);
                }
                after = name;
                lastId = id;
                yield return At(last, ordinal);
            }
        }
    }

    internal async Task<bool> IsCompleteAsync(CancellationToken ct)
    {
        int count = 0;
        await foreach (HistoricalNumericalObservation _ in ReadAsync(ct).ConfigureAwait(false))
        {
            count++;
        }
        return count == Schedule.Entries.Count;
    }

    private async Task<HistoricalNumericalBatch> ReadBatchAsync(DocumentId id, CancellationToken ct)
    {
        using DocumentSession session = await store.OpenAsync(id, verification: VerificationMode.StoredBytes,
            ct: ct).ConfigureAwait(false);
        if (session.Descriptor.Codec != DocumentCodec.HistoricalNumericalCapnp)
        {
            throw new InvalidDataException("Historical numerical index references a different document codec.");
        }
        CanonicalDigest? canonical = session.Descriptor.Canonical;
        HistoricalNumericalBatch batch = session.InspectStoredBytes(bytes =>
            CapnpWire.HashCanonical(CapnpWire.Unframe(bytes)) == canonical?.Value
                ? HistoricalNumericalBatch.Decode(bytes)
                : throw new InvalidDataException("Historical numerical batch differs from its canonical identity."));
        Validate(batch);
        List<string> references = await store.HistoricalBatchReferencesAsync(id, batch.Observations.Count + 1, ct).ConfigureAwait(false);
        return references.SequenceEqual(batch.Observations.Select(row => Key(row.Ordinal)), StringComparer.Ordinal)
            ? batch : throw new InvalidDataException("Historical numerical batch has missing or inconsistent ordinal references.");
    }

    private void Validate(HistoricalNumericalBatch batch)
    {
        if (batch.ScheduleDocument != binding.Id.Value || batch.ScheduleBlob != binding.Blob.Value)
        {
            throw new InvalidDataException("Historical numerical batch belongs to another schedule.");
        }
        foreach (HistoricalNumericalObservation observation in batch.Observations)
        {
            observation.ValidateAgainst(Schedule);
        }
    }

    private static HistoricalNumericalObservation At(HistoricalNumericalBatch batch, int ordinal) =>
        batch.Observations.FirstOrDefault(row => row.Ordinal == ordinal)
        ?? throw new InvalidDataException("Historical numerical index does not match the retained batch.");

    private static string Key(int ordinal) => string.Create(CultureInfo.InvariantCulture, $"{OrdinalPrefix}{ordinal:D5}");
}
