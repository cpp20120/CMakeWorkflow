using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Storage.Documents;

internal static class QueueMutationHistoryImportTests
{
    internal static async Task RunAsync(string root)
    {
        string run = Directory.CreateDirectory(Path.Combine(root, "queue-mutation-history")).FullName;
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        Guid trialId = Guid.NewGuid();
        string trial = trialId.ToString("N");
        string storePath = CampaignEvidenceDocuments.TrialStorePath(run, trial);
        QueueMutationDefinitionEvidence definition = new(run, "c++", "123", 48, 48, 30, new string('a', 64),
            new string('b', 64));
        DocumentDescriptor input = await CampaignEvidenceDocuments.PublishAsync(storePath, definition.Encode(),
            DocumentCodec.QueueMutationDefinitionCapnp, "definition", null, ct);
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
            throw new InvalidOperationException("Queue mutation History fixture command failed.");
        }

        QueueMutationObservationEvidence[] observations =
        [
            new("baseline", "PASS", ""),
            new("discard-push-payload", "KILLED(assertion)", ""),
            new("discard-pop-payload", "KILLED(assertion)", ""),
            new("lie-about-full-push", "KILLED(assertion)", ""),
            new("lie-about-successful-pop", "KILLED(assertion)", "")
        ];
        JsonObject results = [];
        foreach (QueueMutationObservationEvidence entry in observations)
        {
            results[entry.Name] = new JsonObject { ["status"] = entry.Status, ["output"] = entry.Output };
        }

        JsonObject projection = new()
        {
            ["compiler"] = definition.Compiler,
            ["seed"] = definition.Seed,
            ["cases"] = definition.Cases,
            ["steps"] = definition.Steps,
            ["results"] = results
        };
        // Independent legacy-shaped JSON projection; no production report file is written.
        string reportSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            projection.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n")));
        QueueMutationResultEvidence result = new(trial, input.Id.Value, "succeeded", reportSha, observations, null);
        DocumentDescriptor output = await CampaignEvidenceDocuments.PublishAsync(storePath, result.Encode(),
            DocumentCodec.QueueMutationResultCapnp, "result", null, ct);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CampaignTerminalEvidence terminal = await journal.SealAsync(
            new("mutation", "report.json", result.ReportSha256, now, now, "succeeded")
            {
                IsQueueMutation = true,
                DefinitionDocumentId = input.Id.Value,
                DefinitionBlobId = input.Blob.Value,
                ResultDocumentId = output.Id.Value,
                ResultBlobId = output.Blob.Value
            });
        string marker = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, CampaignTerminalEvidence.FileName);
        await File.WriteAllBytesAsync(marker, terminal.Encode(), ct);
        using HistoryStore history = new(Path.Combine(root, "queue-mutation-history.sqlite"));
        string imported = await history.ImportAsync(run, false);
        string reimported = await history.ImportAsync(run, false);
        if (!imported.Contains("Imported 1", StringComparison.Ordinal) ||
            !reimported.Contains("unchanged 1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("History did not import native queue mutation without JSON.");
        }

        Console.WriteLine("Queue mutation History import without JSON passed.");
    }
}