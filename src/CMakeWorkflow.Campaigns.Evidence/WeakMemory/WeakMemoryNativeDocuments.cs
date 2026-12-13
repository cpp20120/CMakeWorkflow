using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.WeakMemory;

internal static class WeakMemoryNativeDocuments
{
    internal static async Task<(WeakMemoryDefinitionEvidence Definition, WeakMemoryResultEvidence Result)> ReadAsync(
        string run,
        CampaignTerminalEvidence terminal, Action<string>? guard, CancellationToken ct)
    {
        if (terminal.Campaign != "weak-memory" || terminal.TrialJournal is not { } trial ||
            terminal.DefinitionDocumentId is not { } definitionId ||
            terminal.DefinitionBlobId is not { } definitionBlob ||
            terminal.ResultDocumentId is not { } resultId || terminal.ResultBlobId is not { } resultBlob)
        {
            throw new InvalidDataException("Missing native weak-memory bindings.");
        }

        string store = CampaignEvidenceDocuments.TrialStorePath(run, trial);
        WeakMemoryDefinitionEvidence definition = await CampaignEvidenceDocuments.ReadAsync(store, "definition",
            CampaignDocumentBinding.Parse(definitionId, definitionBlob, DocumentCodec.WeakMemoryDefinitionCapnp),
            WeakMemoryDefinitionEvidence.Decode, guard, ct);
        WeakMemoryResultEvidence result = await CampaignEvidenceDocuments.ReadAsync(store, "result",
            CampaignDocumentBinding.Parse(resultId, resultBlob, DocumentCodec.WeakMemoryResultCapnp),
            WeakMemoryResultEvidence.Decode, guard, ct);
        if (result.TrialJournal != trial || result.DefinitionDocumentId != definitionId ||
            result.Status != terminal.Status ||
            result.ReportSha256 != terminal.ReportSha256 || (terminal.HistoricalTerminalSha256 is null &&
                                                             (result.Checks.Any(item => item.TimedOut is null) ||
                                                              !MatchesProjection(definition, result))))
        {
            throw new InvalidDataException("Weak-memory documents differ from terminal evidence.");
        }

        result.VerifyPlan(definition, terminal.HistoricalTerminalSha256 is not null);
        VerifySelection(definition, result);
        return (definition, result);
    }

    // Previously emitted Windows reports use CRLF internally and a final LF.
    internal static bool MatchesProjection(WeakMemoryDefinitionEvidence definition, WeakMemoryResultEvidence result) =>
        CampaignEvidenceHash.Hash(WeakMemoryObservations.Project(definition, result)) == result.ReportSha256 ||
        CampaignEvidenceHash.Hash(WeakMemoryObservations.Project(definition, result, "\r\n")) == result.ReportSha256;

    internal static void VerifySelection(WeakMemoryDefinitionEvidence definition, WeakMemoryResultEvidence result)
    {
        foreach (WeakMemoryCheckEvidence check in result.Checks)
        {
            string[] parts = check.Key.Split('/');
            if (parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace) ||
                (definition.Protocol != "all" && parts[0] != definition.Protocol) ||
                (definition.Mutant is not null && parts[1] != "baseline" && parts[1] != definition.Mutant) ||
                check.Adapter != $"{parts[0]}-{parts[1]}.hpp" ||
                check.Kind != (parts[1] == "baseline" ? "baseline" :
                    check.Expected.SequenceEqual(["SUCCESS"]) ? "survivor-control" : "counterexample"))
            {
                throw new InvalidDataException("Weak-memory check differs from admitted selection.");
            }
        }
    }
}