using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.Mutation;

internal static class MutationNativeRun
{
    internal static Task<int> RunAsync(string reportPath, MutationDefinitionEvidence definition,
        MutationObservations observations, Func<CampaignTrialEvidence, Task<int>> execute, CancellationToken ct)
    {
        return definition.CatalogSha256 is null
            ? throw new InvalidDataException("Fresh mutation admission requires a catalog identity.")
            : RunCoreAsync(reportPath, DocumentCodec.MutationDefinitionCapnp, definition.Encode(), (trial, document, status) =>
        {
            if (observations.Baseline.Count == 0)
            {
                return null;
            }
            byte[] report = observations.Project(definition);
            MutationResultEvidence result = new(trial, document, status, Hash(report), observations.Baseline, observations.Mutants);
            return (report, result.Encode());
        }, execute, ct);
    }

    internal static Task<int> RunQueueAsync(string reportPath, QueueMutationDefinitionEvidence definition,
        QueueMutationObservations observations, Func<CampaignTrialEvidence, Task<int>> execute, CancellationToken ct)
    {
        return definition.CatalogSha256 is null || definition.SourceTextSha256 is null
            ? throw new InvalidDataException("Fresh queue mutation admission requires catalog and source identities.")
            : RunCoreAsync(reportPath, DocumentCodec.QueueMutationDefinitionCapnp, definition.Encode(), (trial, document, status) =>
        {
            if (observations.Results.Count == 0 && observations.CompileFailure is null)
            {
                return null;
            }
            byte[] report = QueueMutationObservations.Project(definition, observations.Results);
            QueueMutationResultEvidence result = new(trial, document, status, Hash(report), observations.Results, observations.CompileFailure);
            return (report, result.Encode());
        }, execute, ct);
    }

    internal static Task<int> RunWeakMemoryAsync(string reportPath, WeakMemoryDefinitionEvidence definition,
        global::CMakeWorkflow.Campaigns.WeakMemory.WeakMemoryObservations observations, Func<CampaignTrialEvidence, Task<int>> execute, CancellationToken ct) =>
        definition.Plan.Count == 0 ? throw new InvalidDataException("Fresh weak-memory admission requires a plan.") :
        RunCoreAsync(reportPath, DocumentCodec.WeakMemoryDefinitionCapnp, definition.Encode(), (trial, document, status) =>
        {
            if (!observations.HasEvidence)
            {
                return null;
            }
            byte[] report = observations.Project(definition);
            WeakMemoryResultEvidence result = observations.Result(trial, document, status, Hash(report));
            result.VerifyPlan(definition, historical: false);
            global::CMakeWorkflow.Campaigns.WeakMemory.WeakMemoryNativeDocuments.VerifySelection(definition, result);
            return (report, result.Encode());
        }, execute, ct);

    private static async Task<int> RunCoreAsync(string reportPath, DocumentCodec definitionCodec, byte[] definitionFrame,
        Func<string, string, string, (byte[] Projection, byte[] Frame)?> complete,
        Func<CampaignTrialEvidence, Task<int>> execute, CancellationToken ct)
    {
        bool queue = definitionCodec == DocumentCodec.QueueMutationDefinitionCapnp;
        bool weakMemory = definitionCodec == DocumentCodec.WeakMemoryDefinitionCapnp;
        string campaign = weakMemory ? "weak-memory" : "mutation";
        DocumentCodec resultCodec = weakMemory ? DocumentCodec.WeakMemoryResultCapnp
            : queue ? DocumentCodec.QueueMutationResultCapnp : DocumentCodec.MutationResultCapnp;
        reportPath = Path.GetFullPath(reportPath);
        string output = Path.GetDirectoryName(reportPath)!;
        string root = Path.Combine(output, CampaignTerminalEvidence.DirectoryName);
        string authority = Path.Combine(root, CampaignTerminalEvidence.FileName);
        string projection = Path.Combine(output, "campaign-completion.json");
        string lockPath = Path.Combine(root, ".lock");
        foreach (string path in new[] { output, root, authority, authority + ".tmp", projection, projection + ".tmp",
                     lockPath, reportPath, reportPath + ".tmp" })
        {
            ArtifactStoreFiles.RequireUnredirected(path);
        }
        if (string.Equals(reportPath, projection, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Report cannot overwrite campaign completion.", nameof(reportPath));
        }
        _ = Directory.CreateDirectory(root);
        using FileStream lease = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        ct.ThrowIfCancellationRequested();
        File.Delete(authority);
        DurableByteWriter.SyncDeploymentDirectory(root);
        File.Delete(projection);
        File.Delete(reportPath);
        DurableByteWriter.SyncDeploymentDirectory(output);

        Guid id = Guid.NewGuid();
        string trial = id.ToString("N");
        string store = CampaignEvidenceDocuments.TrialStorePath(output, trial);
        DocumentDescriptor admitted = await CampaignEvidenceDocuments.PublishAsync(store, definitionFrame, definitionCodec,
            "definition", null, ct);
        CampaignTrialEvidence trials = CampaignTrialEvidence.Begin(output, campaign, reportPath,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["definitionDocumentId"] = admitted.Id.Value,
                ["definitionBlobId"] = admitted.Blob.Value
            }, trialId: id);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        string status = "failed";
        try
        {
            int code = await execute(trials);
            status = code == 0 ? "succeeded" : "failed";
            return code;
        }
        catch (OperationCanceledException)
        {
            status = "canceled";
            throw;
        }
        finally
        {
            // No observations: leave an incomplete, fenced invocation rather than
            // fabricating a terminal result from an earlier report or unknown effects.
            if (complete(trial, admitted.Id.Value, status) is { } result)
            {
                DocumentDescriptor retained = await CampaignEvidenceDocuments.PublishAsync(store, result.Frame, resultCodec,
                    "result", null, CancellationToken.None);
                CampaignTerminalEvidence terminal = new(campaign, Path.GetFileName(reportPath), Hash(result.Projection),
                    started, DateTimeOffset.UtcNow, status)
                {
                    IsQueueMutation = queue,
                    DefinitionDocumentId = admitted.Id.Value,
                    DefinitionBlobId = admitted.Blob.Value,
                    ResultDocumentId = retained.Id.Value,
                    ResultBlobId = retained.Blob.Value
                };
                terminal = await trials.SealAsync(terminal);
                await DurableByteWriter.WriteAsync(authority, terminal.Encode(), CancellationToken.None);
                await DurableByteWriter.WriteAsync(reportPath, result.Projection, CancellationToken.None);
                CampaignCompletion completion = new(2, terminal.Campaign, terminal.Report, terminal.ReportSha256,
                    terminal.StartedAt, terminal.FinishedAt, terminal.Status);
                await DurableByteWriter.WriteAsync(projection, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(completion,
                    CampaignCompletionJson.Default.CampaignCompletion) + "\n"), CancellationToken.None);
            }
        }
    }

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
