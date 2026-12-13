using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.Mutation;

internal static class MutationNativeDocuments
{
    internal static string StorePath(string run, string trial) => CampaignEvidenceDocuments.TrialStorePath(run, trial);

    internal static string BlobPath(string run, string trial, string blob) =>
        CampaignEvidenceDocuments.BlobPath(StorePath(run, trial), new(blob));

    internal static Task<DocumentDescriptor> PublishDefinitionAsync(string run, string trial,
        MutationDefinitionEvidence definition,
        CancellationToken ct) => CampaignEvidenceDocuments.PublishAsync(StorePath(run, trial), definition.Encode(),
        DocumentCodec.MutationDefinitionCapnp, "definition", null, ct);

    internal static Task<DocumentDescriptor> PublishResultAsync(string run, string trial, MutationResultEvidence result,
        CancellationToken ct) => CampaignEvidenceDocuments.PublishAsync(StorePath(run, trial), result.Encode(),
        DocumentCodec.MutationResultCapnp, "result", null, ct);

    internal static async Task<(MutationDefinitionEvidence Definition, MutationResultEvidence Result)> ReadAsync(
        string run,
        CampaignTerminalEvidence terminal, Action<string>? guard, CancellationToken ct)
    {
        if (terminal.Campaign != "mutation" || terminal.IsQueueMutation || terminal.TrialJournal is not { } trial ||
            terminal.DefinitionDocumentId is not { } definitionId ||
            terminal.DefinitionBlobId is not { } definitionBlob ||
            terminal.ResultDocumentId is not { } resultId || terminal.ResultBlobId is not { } resultBlob)
        {
            throw new InvalidDataException("Missing native protocol mutation bindings.");
        }

        string store = StorePath(run, trial);
        MutationDefinitionEvidence definition = await CampaignEvidenceDocuments.ReadAsync(store, "definition",
            CampaignDocumentBinding.Parse(definitionId, definitionBlob, DocumentCodec.MutationDefinitionCapnp),
            MutationDefinitionEvidence.Decode, guard, ct);
        MutationResultEvidence result = await CampaignEvidenceDocuments.ReadAsync(store, "result",
            CampaignDocumentBinding.Parse(resultId, resultBlob, DocumentCodec.MutationResultCapnp),
            MutationResultEvidence.Decode, guard, ct);
        return result.TrialJournal != trial || result.DefinitionDocumentId != definitionId ||
               result.Status != terminal.Status ||
               result.ReportSha256 != terminal.ReportSha256 || (definition.CatalogSha256 is null) !=
               (terminal.HistoricalTerminalSha256 is not null)
            ? throw new InvalidDataException("Protocol mutation documents differ from terminal evidence.")
            : ((MutationDefinitionEvidence Definition, MutationResultEvidence Result))(definition, result);
    }
}