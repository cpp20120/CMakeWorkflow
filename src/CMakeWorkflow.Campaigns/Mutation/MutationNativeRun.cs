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
    internal static async Task<int> RunAsync(string reportPath, MutationDefinitionEvidence definition,
        MutationObservations observations, Func<CampaignTrialEvidence, Task<int>> execute, CancellationToken ct)
    {
        if (definition.CatalogSha256 is null)
        {
            throw new InvalidDataException("Fresh mutation admission requires a catalog identity.");
        }
        _ = definition.Encode();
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
        DocumentDescriptor admitted = await MutationNativeDocuments.PublishDefinitionAsync(output, trial, definition, ct);
        CampaignTrialEvidence trials = CampaignTrialEvidence.Begin(output, "mutation", reportPath,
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
            if (observations.Baseline.Count > 0)
            {
                byte[] publicReport = observations.Project(definition);
                MutationResultEvidence result = new(trial, admitted.Id.Value, status, Hash(publicReport),
                    observations.Baseline, observations.Mutants);
                DocumentDescriptor retained = await MutationNativeDocuments.PublishResultAsync(output, trial, result, CancellationToken.None);
                CampaignTerminalEvidence terminal = new("mutation", Path.GetFileName(reportPath), result.ReportSha256,
                    started, DateTimeOffset.UtcNow, status)
                {
                    DefinitionDocumentId = admitted.Id.Value,
                    DefinitionBlobId = admitted.Blob.Value,
                    ResultDocumentId = retained.Id.Value,
                    ResultBlobId = retained.Blob.Value
                };
                terminal = await trials.SealAsync(terminal);
                await DurableByteWriter.WriteAsync(authority, terminal.Encode(), CancellationToken.None);
                await DurableByteWriter.WriteAsync(reportPath, publicReport, CancellationToken.None);
                CampaignCompletion completion = new(2, terminal.Campaign, terminal.Report, terminal.ReportSha256,
                    terminal.StartedAt, terminal.FinishedAt, terminal.Status);
                await DurableByteWriter.WriteAsync(projection, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(completion,
                    CampaignCompletionJson.Default.CampaignCompletion) + "\n"), CancellationToken.None);
            }
        }
    }

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
