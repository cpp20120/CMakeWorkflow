using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Storage.Documents;

internal static class MutationHistoryImportTests
{
    internal static async Task RunAsync(string root)
    {
        string run = Directory.CreateDirectory(Path.Combine(root, "mutation-history")).FullName;
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        Guid trialId = Guid.NewGuid();
        string trial = trialId.ToString("N");
        string storePath = CampaignEvidenceDocuments.TrialStorePath(run, trial);
        MutationDefinitionEvidence definition = new(run, "all", "c++", "123", 48, 48, 30, new string('a', 64));
        DocumentDescriptor input = await CampaignEvidenceDocuments.PublishAsync(storePath, definition.Encode(),
            DocumentCodec.MutationDefinitionCapnp, "definition", null, ct);
        CampaignTrialEvidence journal = CampaignTrialEvidence.Begin(run, "mutation", "report.json",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["definitionDocumentId"] = input.Id.Value,
                ["definitionBlobId"] = input.Blob.Value
            }, trialId: trialId);
        CommandResult observed = await journal.RunAsync("cmake", ["-E", "echo", "observed"], run,
            TimeSpan.FromSeconds(30), null, ct);
        if (observed.ExitCode != 0)
        {
            throw new InvalidOperationException("Mutation History fixture command failed.");
        }

        MutationResultEvidence result = new(trial, input.Id.Value, "succeeded", new string('b', 64),
            [new("graph", "PASS", "")], [new("graph-drop", "graph", "task_graph", "KILLED(property)", 0.25, "")]);
        DocumentDescriptor output = await CampaignEvidenceDocuments.PublishAsync(storePath, result.Encode(),
            DocumentCodec.MutationResultCapnp, "result", null, ct);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CampaignTerminalEvidence terminal = await journal.SealAsync(
            new("mutation", "report.json", result.ReportSha256, now, now, "succeeded")
            {
                DefinitionDocumentId = input.Id.Value,
                DefinitionBlobId = input.Blob.Value,
                ResultDocumentId = output.Id.Value,
                ResultBlobId = output.Blob.Value
            });
        string marker = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, CampaignTerminalEvidence.FileName);
        await File.WriteAllBytesAsync(marker, terminal.Encode(), ct);
        using HistoryStore history = new(Path.Combine(root, "mutation-history.sqlite"));
        string imported = await history.ImportAsync(run, false);
        string reimported = await history.ImportAsync(run, false);
        if (!imported.Contains("Imported 1", StringComparison.Ordinal) ||
            !reimported.Contains("unchanged 1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("History did not import native mutation without JSON.");
        }

        Console.WriteLine("Protocol mutation History import without JSON passed.");
    }
}