using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.Mutation;

internal static class QueueMutationNativeDocuments
{
    internal static async Task<(QueueMutationDefinitionEvidence Definition, QueueMutationResultEvidence Result)>
        ReadAsync(string run,
            CampaignTerminalEvidence terminal, Action<string>? guard, CancellationToken ct)
    {
        if (terminal.Campaign != "mutation" || !terminal.IsQueueMutation || terminal.TrialJournal is not { } trial ||
            terminal.DefinitionDocumentId is not { } definitionId ||
            terminal.DefinitionBlobId is not { } definitionBlob ||
            terminal.ResultDocumentId is not { } resultId || terminal.ResultBlobId is not { } resultBlob)
        {
            throw new InvalidDataException("Missing native queue mutation bindings.");
        }

        string store = CampaignEvidenceDocuments.TrialStorePath(run, trial);
        QueueMutationDefinitionEvidence definition = await CampaignEvidenceDocuments.ReadAsync(store, "definition",
            CampaignDocumentBinding.Parse(definitionId, definitionBlob, DocumentCodec.QueueMutationDefinitionCapnp),
            QueueMutationDefinitionEvidence.Decode, guard, ct);
        QueueMutationResultEvidence result = await CampaignEvidenceDocuments.ReadAsync(store, "result",
            CampaignDocumentBinding.Parse(resultId, resultBlob, DocumentCodec.QueueMutationResultCapnp),
            QueueMutationResultEvidence.Decode, guard, ct);
        return result.TrialJournal != trial || result.DefinitionDocumentId != definitionId ||
               result.Status != terminal.Status ||
               result.ReportSha256 != terminal.ReportSha256 || (definition.CatalogSha256 is null) !=
               (terminal.HistoricalTerminalSha256 is not null) ||
               (terminal.HistoricalTerminalSha256 is null && !MatchesProjection(definition, result))
            ? throw new InvalidDataException("Queue mutation documents differ from terminal evidence.")
            : ((QueueMutationDefinitionEvidence Definition, QueueMutationResultEvidence Result))(definition, result);
    }

    // Previously emitted Windows reports use CRLF internally and a final LF.
    internal static bool MatchesProjection(QueueMutationDefinitionEvidence definition,
        QueueMutationResultEvidence result) =>
        CampaignEvidenceHash.Hash(QueueMutationObservations.Project(definition, result.Observations)) ==
        result.ReportSha256 ||
        CampaignEvidenceHash.Hash(QueueMutationObservations.Project(definition, result.Observations, "\r\n")) ==
        result.ReportSha256;
}