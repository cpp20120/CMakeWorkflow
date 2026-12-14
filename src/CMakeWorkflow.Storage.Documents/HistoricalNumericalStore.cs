using System.Globalization;
using System.Runtime.CompilerServices;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Storage.Documents;

// The ordered journal admits the schedule. This separate, version-fenced
// Document Store takes an immutable reference to the same schedule identity.
internal sealed class HistoricalNumericalStore(
    DocumentStore store,
    DocumentDescriptor binding,
    HistoricalScheduleEvidence schedule,
    string run,
    OrderedCommandJournal.HistoricalScheduleReference admitted,
    OrderedCommandJournal journal)
{
    internal const string NamespaceName = "historical.numerical";
    internal const string ScheduleReference = "schedule";
    private const string OrdinalPrefix = "numerical/";
    private const int PageSize = 128;

    internal HistoricalScheduleEvidence Schedule { get; } = schedule;

    internal const string MigrationNamespaceName = "historical.migration";
    internal const string LegacyMarkerName = "historical-completion.json";
    internal const string CatalogMarkerName = ArtifactStoreFiles.DocumentCatalogName;

    internal static bool IsNativeRun(string run, Action<string>? guard = null)
    {
        return OrderedCommandJournal.Exists(run)
            ? new OrderedCommandJournal(run, historicalAuthority: true).IsHistoricalWriter(guard)
            : !Path.Exists(Path.Combine(run, NamespaceName))
                ? false
                : throw new InvalidDataException(
                    "Historical numerical evidence is present without its ordered command journal.");
    }

    internal static bool IsHistoricalCandidate(string run) =>
        Path.Exists(Path.Combine(run, NamespaceName)) || Path.Exists(Path.Combine(run, "historical.documents")) ||
        File.Exists(Path.Combine(run, LegacyMarkerName));

    internal static string CatalogPath(string run) => Path.Combine(run, NamespaceName, CatalogMarkerName);

    internal static async Task<(HistoricalNumericalStore Store, VerifiedHistoricalCompletion? Completion)>
        ReadAuthorityAsync(
            string run, Action<string>? guard, CancellationToken ct)
    {
        OrderedCommandJournal journal = new(run, historicalAuthority: true);
        HistoricalDocumentReference? receipt = journal.FindHistoricalMigration(guard);
        string legacy = Path.Combine(run, LegacyMarkerName);
        if (receipt is null && File.Exists(legacy))
        {
            throw new InvalidDataException("Legacy and native historical completion authorities coexist.");
        }

        HistoricalNumericalStore store =
            await OpenCoreAsync(run, create: false, authority: true, fault: null, ct, guard)
                .ConfigureAwait(false);
        VerifiedHistoricalCompletion? completed = await store.ReadCompletionAsync(ct).ConfigureAwait(false);
        if (receipt is null)
        {
            return (store, completed);
        }

        DocumentStore archive = DocumentStore.OpenHistoricalSeries(Path.Combine(run, MigrationNamespaceName), guard);
        (DocumentDescriptor descriptor, HistoricalMigrationEvidence evidence) = await archive.ReadHistoricalSeriesAsync(
                    "receipt", DocumentCodec.HistoricalMigrationCapnp, HistoricalMigrationEvidence.Decode, ct)
                .ConfigureAwait(false)
            ?? throw new InvalidDataException("The migrated historical run has no retained receipt.");
        if (completed is null ||
            new HistoricalDocumentReference(descriptor.Id.Value, descriptor.Blob.Value) != receipt ||
            evidence.Admission != completed.Completion.Admission)
        {
            throw new InvalidDataException("The historical migration receipt disagrees with native completion.");
        }

        if (File.Exists(legacy))
        {
            guard?.Invoke(legacy);
            ArtifactStoreFiles.RequireUnredirected(legacy);
            if (!string.Equals(await Core.CommandExecution.Sha256Async(legacy, ct).ConfigureAwait(false),
                    evidence.LegacyCompletion, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The archived legacy completion marker has changed.");
            }
        }

        return (store, completed with { Migration = evidence });
    }

    internal static Task<HistoricalNumericalStore> OpenMigrationAsync(string run, string journalPath, bool create,
        CancellationToken ct) =>
        OpenCoreAsync(run, create, authority: true, fault: null, ct, stagedJournal: journalPath);

    internal static Task<HistoricalNumericalStore> OpenAsync(string run, bool create,
        CancellationToken ct, Action<StoreFault>? fault = null) =>
        OpenCoreAsync(run, create, authority: false, fault, ct);

    internal static Task<HistoricalNumericalStore> OpenAuthorityAsync(string run, bool create,
        CancellationToken ct, Action<StoreFault>? fault = null) =>
        OpenCoreAsync(run, create, authority: true, fault, ct);

    private static async Task<HistoricalNumericalStore> OpenCoreAsync(string run, bool create, bool authority,
        Action<StoreFault>? fault, CancellationToken ct, Action<string>? guard = null, string? stagedJournal = null)
    {
        run = DirectoryIdentity.CanonicalExistingDirectory(run, allowMissing: true);
        OrderedCommandJournal journal = new(run, historicalAuthority: authority, journalPath: stagedJournal);
        if (authority && create && stagedJournal is null && (File.Exists(Path.Combine(run, "manifest.json")) ||
                                                             File.Exists(
                                                                 Path.Combine(run, "historical-completion.json"))))
        {
            throw new InvalidDataException("Historical legacy authority requires explicit offline migration.");
        }

        OrderedCommandJournal.HistoricalScheduleReference admitted = (authority && create
                                                                         ? journal.ReadHistoricalAdmissionSchedule()
                                                                         : journal.FindHistoricalSchedule(guard))
                                                                     ?? throw new InvalidDataException(
                                                                         "Historical numerical evidence requires a retained schedule.");
        string root = Path.Combine(run, NamespaceName);
        DocumentStore documents;
        if (create)
        {
            HistoricalScheduleEvidence retained =
                await HistoricalScheduleDocuments.ReadAsync(run, admitted, null, ct).ConfigureAwait(false);
            documents = await (authority
                ? DocumentStore.InitializeHistoricalAuthorityStoreAsync(root, ct)
                : DocumentStore.InitializeHistoricalNumericalStoreAsync(root, null, ct)).ConfigureAwait(false);
            _ = await documents.PublishHistoricalScheduleAsync(retained.Encode(), ct).ConfigureAwait(false);
            if (authority && stagedJournal is null)
            {
                journal.EnableHistoricalAuthority(admitted);
            }
        }

        // Install fault injection after bootstrap, so it only observes batch commits.
        documents = authority
            ? DocumentStore.OpenHistoricalAuthorityStore(root, fault, guard)
            : DocumentStore.OpenHistoricalNumericalStore(root, fault);
        DocumentDescriptor descriptor =
            await documents.ResolveReferenceAsync(ScheduleReference, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Historical numerical schedule reference is missing.");
        if (descriptor.Codec != DocumentCodec.HistoricalScheduleCapnp ||
            descriptor.Id.Value != admitted.Document || descriptor.Blob.Value != admitted.Blob)
        {
            throw new InvalidDataException("Historical numerical store differs from the admitted schedule.");
        }

        using DocumentSession session = await documents.OpenAsync(descriptor.Id,
            verification: VerificationMode.StoredBytes,
            ct: ct).ConfigureAwait(false);
        HistoricalScheduleEvidence opened = session.InspectStoredBytes(HistoricalScheduleEvidence.Decode);
        return opened.PublicSha256 == admitted.PublicSha256
            ? new(documents, descriptor, opened, run, admitted, journal)
            : throw new InvalidDataException("Historical schedule projection identity differs from admission.");
    }

    internal Task<DocumentDescriptor> SealAsync(CancellationToken ct) =>
        store.SealHistoricalAsync(journal, admitted, binding, Schedule, ct);

    internal Task<DocumentDescriptor?> VerifySealAsync(CancellationToken ct) =>
        store.VerifyHistoricalSealAsync(journal, admitted, binding, Schedule, ct);

    internal HistoricalDocumentReference ScheduleReferenceIdentity => new(binding.Id.Value, binding.Blob.Value);

    internal Task<DocumentDescriptor>
        PublishAdmissionAsync(HistoricalAdmissionEvidence admission, CancellationToken ct) =>
        store.PublishHistoricalAdmissionAsync(run, binding, Schedule, admission, ct);

    internal Task<(DocumentDescriptor Descriptor, HistoricalAdmissionEvidence Evidence)?> ReadAdmissionAsync(
        CancellationToken ct) =>
        store.ReadHistoricalAdmissionAsync(binding, Schedule, ct);

    internal Task<DocumentDescriptor> PublishResultAsync(HistoricalResultEvidence result, CancellationToken ct) =>
        store.PublishHistoricalResultAsync(run, journal, admitted, binding, Schedule, result, ct);

    internal Task<DocumentDescriptor> PublishCompletionAsync(long finishedUtcTicks, CancellationToken ct) =>
        store.PublishHistoricalCompletionAsync(run, journal, admitted, binding, Schedule, finishedUtcTicks, ct);

    internal Task<VerifiedHistoricalCompletion?> ReadCompletionAsync(CancellationToken ct) =>
        store.ReadHistoricalCompletionAsync(run, journal, admitted, binding, Schedule, ct);

    internal Task<bool> HasVerifiedResultAsync(CancellationToken ct) =>
        store.HasVerifiedHistoricalResultAsync(run, journal, admitted, binding, Schedule, ct);

    internal Task<DocumentDescriptor> AppendAsync(IReadOnlyList<HistoricalNumericalObservation> observations,
        CancellationToken ct)
    {
        HistoricalNumericalObservation[] rows = [.. observations];
        HistoricalNumericalBatch batch = new(binding.Id.Value, binding.Blob.Value, rows);
        Validate(batch);
        return store.PublishHistoricalBatchAsync(batch, ct);
    }

    internal async Task<HistoricalNumericalObservation?> FindAsync(int ordinal, string kind, CancellationToken ct)
    {
        if (ordinal < 0 || ordinal >= Schedule.Entries.Count || Schedule.Entries[ordinal].Kind != kind)
        {
            throw new ArgumentException("Measurement ordinal and kind must match the admitted schedule.",
                nameof(ordinal));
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
            List<(string Name, DocumentId Id)> page =
                await store.HistoricalOrdinalPageAsync(after, PageSize, ct).ConfigureAwait(false);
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
                if (name.Length != OrdinalPrefix.Length + 5 ||
                    !name.StartsWith(OrdinalPrefix, StringComparison.Ordinal) ||
                    !int.TryParse(name.AsSpan(OrdinalPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture,
                        out int ordinal) ||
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
        List<string> references = await store.HistoricalBatchReferencesAsync(id, batch.Observations.Count + 1, ct)
            .ConfigureAwait(false);
        return references.SequenceEqual(batch.Observations.Select(row => Key(row.Ordinal)), StringComparer.Ordinal)
            ? batch
            : throw new InvalidDataException(
                "Historical numerical batch has missing or inconsistent ordinal references.");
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

    internal static string Key(int ordinal) =>
        string.Create(CultureInfo.InvariantCulture, $"{OrdinalPrefix}{ordinal:D5}");
}