using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Storage.Documents;

internal static class WeakMemoryHistoryImportTests
{
    internal static async Task RunAsync(string root)
    {
        string run = Directory.CreateDirectory(Path.Combine(root, "weak-memory-history")).FullName;
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        Guid trialId = Guid.NewGuid();
        string trial = trialId.ToString("N");
        string store = CampaignEvidenceDocuments.TrialStorePath(run, trial);
        WeakMemoryDefinitionEvidence definition = new(run, "deque", run, "cc", 30, null,
            [new("deque/baseline/publication", ["SUCCESS"])]);
        DocumentDescriptor input = await CampaignEvidenceDocuments.PublishAsync(store, definition.Encode(),
            DocumentCodec.WeakMemoryDefinitionCapnp, "definition", null, ct);
        CampaignTrialEvidence journal = CampaignTrialEvidence.Begin(run, "weak-memory", "report.json",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["definitionDocumentId"] = input.Id.Value,
                ["definitionBlobId"] = input.Blob.Value
            }, trialId: trialId);
        CommandResult observed = await journal.RunAsync("cmake", ["-E", "echo", "observed"], run,
            TimeSpan.FromSeconds(30), null, ct);
        if (observed.ExitCode != 0)
        {
            throw new InvalidOperationException("Weak-memory History fixture failed.");
        }

        // Independent legacy-shaped report; native result must render identical bytes.
        const string projection = /*lang=json,strict*/ """
                                  {
                                    "compiler": "cc",
                                    "search": "per-check",
                                    "execution_depth_limit": 200,
                                    "sources": {},
                                    "checks": {
                                      "deque/baseline/publication": {
                                        "kind": "baseline",
                                        "matched_expectation": true,
                                        "status": "SUCCESS",
                                        "expected": [
                                          "SUCCESS"
                                        ],
                                        "exit_code": 0,
                                        "executions": 0,
                                        "search": "sched_full",
                                        "context_bound": 0,
                                        "execution_depth_limit": 200,
                                        "adapter": "deque-baseline.hpp",
                                        "output": ""
                                      }
                                    },
                                    "relacy_revision": "unknown",
                                    "compiler_version": "fixture"
                                  }
                                  """;
        string hash =
            Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(projection.ReplaceLineEndings("\n") + "\n")));
        WeakMemoryResultEvidence result = new(trial, input.Id.Value, "succeeded", hash, "unknown", "fixture", [],
        [
            new("deque/baseline/publication", "baseline", true, "SUCCESS", ["SUCCESS"], 0, 0, "sched_full", 0, 200,
                "deque-baseline.hpp", "", false)
        ], null, null);
        DocumentDescriptor output = await CampaignEvidenceDocuments.PublishAsync(store, result.Encode(),
            DocumentCodec.WeakMemoryResultCapnp, "result", null, ct);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CampaignTerminalEvidence terminal = await journal.SealAsync(
            new("weak-memory", "report.json", hash, now, now, "succeeded")
            {
                DefinitionDocumentId = input.Id.Value,
                DefinitionBlobId = input.Blob.Value,
                ResultDocumentId = output.Id.Value,
                ResultBlobId = output.Blob.Value
            });
        string marker = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, CampaignTerminalEvidence.FileName);
        await File.WriteAllBytesAsync(marker, terminal.Encode(), ct);
        using HistoryStore history = new(Path.Combine(root, "weak-memory-history.sqlite"));
        string imported = await history.ImportAsync(run, false);
        string reimported = await history.ImportAsync(run, false);
        if (!imported.Contains("Imported 1", StringComparison.Ordinal) ||
            !reimported.Contains("unchanged 1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("History did not import native weak-memory without JSON.");
        }

        Console.WriteLine("Weak-memory History import without JSON passed.");
    }
}