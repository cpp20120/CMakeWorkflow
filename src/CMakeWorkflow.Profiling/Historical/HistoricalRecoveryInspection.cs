using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Profiling.Historical;

internal static class HistoricalRecoveryInspection
{
    internal static async Task<CampaignRecoveryStatus> InspectAsync(string directory, CancellationToken ct)
    {
        string run = Path.GetFullPath(directory);
        try
        {
            return HistoricalSeriesStore.Exists(run)
                ? await InspectSeriesAsync(run, ct)
                : await InspectCaptureAsync(run, ct);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
                                          Microsoft.Data.Sqlite.SqliteException)
        {
            return new(run, "historical", CampaignRecoveryState.InvalidEvidence, CampaignRecoveryAction.RepairEvidence,
                null, [run], error.Message);
        }
    }

    private static async Task<CampaignRecoveryStatus> InspectCaptureAsync(string run, CancellationToken ct)
    {
        (HistoricalNumericalStore store, VerifiedHistoricalCompletion? terminal) =
            await HistoricalNumericalStore.ReadAuthorityAsync(run, null, ct);
        string id = store.ScheduleReferenceIdentity.Document;
        string[] evidence =
        [
            HistoricalNumericalStore.CatalogPath(run),
            Path.Combine(run, OrderedCommandJournal.NamespaceName, "journal.sqlite")
        ];
        if (terminal is not null)
        {
            return new(id, "historical", CampaignRecoveryState.Terminal, CampaignRecoveryAction.RestoreProjection,
                null, evidence, null, "succeeded");
        }

        _ = await store.ReadAdmissionAsync(ct) ??
            throw new InvalidDataException("Historical capture admission is missing.");
        if (await store.HasVerifiedResultAsync(ct))
        {
            return new(id, "historical", CampaignRecoveryState.PublishedResult,
                CampaignRecoveryAction.PublishCompletion,
                null, evidence, null);
        }

        OrderedCommandJournal journal = new(run, historicalAuthority: true);
        IReadOnlyList<OrderedCommandJournal.Entry> commands = journal.ReadHistoricalDispatch();
        int ordinal = 0;
        OrderedCommandJournal.Entry? stopped = null;
        foreach (OrderedCommandJournal.Entry entry in commands)
        {
            if (stopped is not null)
            {
                throw new InvalidDataException("Historical commands continue past a stopped operation.");
            }

            if (entry.Outcome is not { ReturnCode: 0, TimedOut: false })
            {
                stopped = entry;
                continue;
            }

            bool measurement = entry.Intent.Label.StartsWith("time-", StringComparison.Ordinal) ||
                               entry.Intent.Label.StartsWith("stat-", StringComparison.Ordinal);
            _ = await journal.VerifyHistoricalDispatchAsync(entry, measurement ? store.Schedule : null, ordinal, ct);
            if (measurement)
            {
                ordinal++;
            }
        }

        if (stopped is not null)
        {
            string reason = stopped.RecoveryState == CampaignRecoveryState.UnknownExternalOutcome
                ? "The historical command has an unknown external outcome."
                : "The historical command already completed unsuccessfully.";
            return new(id, "historical", stopped.RecoveryState, CampaignRecoveryAction.PreserveForReconciliation,
                stopped.Intent.Label, evidence, reason);
        }

        int published = 0;
        await foreach (HistoricalNumericalObservation observation in store.ReadAsync(ct))
        {
            if (observation.Ordinal != published++ || published > ordinal)
            {
                throw new InvalidDataException(
                    "Published historical observations extend past the verified command prefix.");
            }
        }

        _ = await store.VerifySealAsync(ct);
        string? operation = ordinal < store.Schedule.Entries.Count ? store.Schedule.Entries[ordinal].Label : null;
        CampaignRecoveryState state = published > 0
            ? CampaignRecoveryState.PartialDomainEvidence
            : commands.Count == 0
                ? CampaignRecoveryState.Admitted
                : CampaignRecoveryState.CommittedOutcome;
        return new(id, "historical", state, CampaignRecoveryAction.VerifyAndContinue, operation, evidence, null);
    }

    private static async Task<CampaignRecoveryStatus> InspectSeriesAsync(string run, CancellationToken ct)
    {
        HistoricalSeriesStore series = await HistoricalSeriesStore.OpenAsync(run, null, null, ct);
        string catalog = Path.Combine(run, HistoricalSeriesStore.NamespaceName,
            HistoricalNumericalStore.CatalogMarkerName);
        if (await series.IsCompleteAsync(ct))
        {
            return new(run, "historical-series", CampaignRecoveryState.Terminal,
                CampaignRecoveryAction.RestoreProjection,
                null, [catalog], null, "succeeded");
        }

        string? source = null;
        for (int i = 0; i < series.Admission.Seeds.Count; i++)
        {
            string child = series.ChildRoot(i);
            VerifiedHistoricalCompletion? terminal = await series.VerifyChildAsync(i, source, ct);
            if (terminal is not null)
            {
                source ??= terminal.Admission.SourceIdentity;
                continue;
            }

            if (!Directory.Exists(child))
            {
                return new(run, "historical-series",
                    i == 0 ? CampaignRecoveryState.Admitted : CampaignRecoveryState.PartialDomainEvidence,
                    CampaignRecoveryAction.VerifyAndContinue, Path.GetFileName(child), [catalog], null);
            }

            CampaignRecoveryStatus status = await InspectCaptureAsync(child, ct);
            return status with { Campaign = "historical-series", Evidence = [catalog, .. status.Evidence] };
        }

        return new(run, "historical-series", CampaignRecoveryState.PartialDomainEvidence,
            CampaignRecoveryAction.PublishCompletion,
            null, [catalog], null);
    }
}