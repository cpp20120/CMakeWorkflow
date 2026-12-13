using System.Globalization;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Storage.Documents;

internal sealed class HistoricalSeriesStore(
    string root,
    DocumentStore documents,
    DocumentDescriptor descriptor,
    HistoricalSeriesAdmission admission,
    Action<string>? guard)
{
    internal const string NamespaceName = "historical.experiments";
    private const string AdmissionReference = "admission";
    private const string CompletionReference = "completion";

    internal HistoricalSeriesAdmission Admission { get; } = admission;

    internal static bool Exists(string root) => Path.Exists(Path.Combine(root, NamespaceName));

    internal static async Task<HistoricalSeriesStore> OpenAsync(string root, HistoricalSeriesAdmission? create,
        Action<string>? guard, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(root, "experiments.json")) || HistoricalNumericalStore.IsHistoricalCandidate(root))
        {
            throw new InvalidDataException(
                "Another historical authority cannot coexist with a native historical series.");
        }

        string path = Path.Combine(root, NamespaceName);
        if (create is not null)
        {
            DocumentStore writer = await DocumentStore.InitializeHistoricalSeriesAsync(path, ct).ConfigureAwait(false);
            _ = await writer.PublishHistoricalSeriesAsync(create.Encode(), DocumentCodec.HistoricalSeriesAdmissionCapnp,
                AdmissionReference, ct).ConfigureAwait(false);
        }

        DocumentStore documents = DocumentStore.OpenHistoricalSeries(path, guard);
        (DocumentDescriptor retained, HistoricalSeriesAdmission admission) =
            await documents.ReadHistoricalSeriesAsync(AdmissionReference, DocumentCodec.HistoricalSeriesAdmissionCapnp,
                HistoricalSeriesAdmission.Decode, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The historical series admission is missing.");
        return new(root, documents, retained, admission, guard);
    }

    internal string ChildRoot(int index) => Path.Combine(root, string.Create(CultureInfo.InvariantCulture,
        $"seed-{index:D3}-{Admission.Seeds[index]}"));

    internal async Task<VerifiedHistoricalCompletion?> VerifyChildAsync(int index, string? sourceIdentity,
        CancellationToken ct)
    {
        string path = ChildRoot(index);
        guard?.Invoke(path);
        ArtifactStoreFiles.RequireUnredirected(path);
        if (!Directory.Exists(path))
        {
            return null;
        }

        if (!HistoricalNumericalStore.IsNativeRun(path, guard))
        {
            throw new InvalidDataException("Historical series child has no supported native admission.");
        }

        (HistoricalNumericalStore child, VerifiedHistoricalCompletion? terminal) =
            await HistoricalNumericalStore.ReadAuthorityAsync(path, guard, ct).ConfigureAwait(false);
        HistoricalScheduleEvidence schedule = child.Schedule;
        bool sameSeries = schedule.Seed == Admission.Seeds[index] && schedule.Algorithm == Admission.Algorithm &&
                          schedule.Strategy == Admission.Strategy && schedule.Scope == Admission.Scope &&
                          schedule.Jobs == Admission.Jobs && schedule.TimingTrials == Admission.TimingTrials &&
                          schedule.StatTrials == Admission.StatTrials &&
                          (sourceIdentity is null || schedule.SourceIdentity == sourceIdentity);
        return sameSeries && await child.ReadAdmissionAsync(ct).ConfigureAwait(false) is not null
            ? terminal
            : throw new InvalidDataException(
                "Historical series child differs from its admitted seed or configuration.");
    }

    internal async Task<bool> IsCompleteAsync(CancellationToken ct)
    {
        (DocumentDescriptor Descriptor, HistoricalSeriesCompletion Value)? retained = await documents
            .ReadHistoricalSeriesAsync(CompletionReference, DocumentCodec.HistoricalSeriesCompletionCapnp,
                HistoricalSeriesCompletion.Decode, ct).ConfigureAwait(false);
        return retained is not null && await VerifyCompletionAsync(retained.Value.Value, ct).ConfigureAwait(false);
    }

    private async Task<bool> VerifyCompletionAsync(HistoricalSeriesCompletion retained, CancellationToken ct)
    {
        HistoricalSeriesCompletion expected = await VerifyChildrenAsync(ct).ConfigureAwait(false);
        return retained.Encode().AsSpan().SequenceEqual(expected.Encode())
            ? true
            : throw new InvalidDataException("Historical series completion differs from its verified children.");
    }

    internal async Task CompleteAsync(CancellationToken ct)
    {
        HistoricalSeriesCompletion completion = await VerifyChildrenAsync(ct).ConfigureAwait(false);
        _ = await documents.PublishHistoricalSeriesAsync(completion.Encode(),
            DocumentCodec.HistoricalSeriesCompletionCapnp,
            CompletionReference, ct).ConfigureAwait(false);
    }

    private async Task<HistoricalSeriesCompletion> VerifyChildrenAsync(CancellationToken ct)
    {
        List<HistoricalSeriesChild> children = new(Admission.Seeds.Count);
        string? source = null;
        for (int i = 0; i < Admission.Seeds.Count; i++)
        {
            VerifiedHistoricalCompletion completed = await VerifyChildAsync(i, source, ct).ConfigureAwait(false)
                                                     ?? throw new InvalidDataException(
                                                         "Historical series has a missing or incomplete child.");
            source ??= completed.Admission.SourceIdentity;
            children.Add(new(Admission.Seeds[i], new(completed.Descriptor.Id.Value, completed.Descriptor.Blob.Value)));
        }

        return new(new(descriptor.Id.Value, descriptor.Blob.Value), source!, children);
    }
}