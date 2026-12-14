using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Campaigns.WeakMemory;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Campaigns.Mutation;

internal static class MutationNativeRun
{
    internal sealed record Invocation(
        string Fingerprint,
        CampaignTrialEvidence.Snapshot? Existing,
        Action<string>? Guard);

    internal static Task<int> RunAsync(string reportPath, MutationDefinitionEvidence definition,
        MutationObservations observations, Func<CampaignTrialEvidence, Task<int>> execute, CancellationToken ct,
        Invocation? invocation = null)
    {
        return definition.CatalogSha256 is null
            ? throw new InvalidDataException("Fresh mutation admission requires a catalog identity.")
            : RunCoreAsync(reportPath, DocumentCodec.MutationDefinitionCapnp, definition.Encode(),
                (trial, document, status) =>
                {
                    if (observations.Baseline.Count == 0)
                    {
                        return null;
                    }

                    byte[] report = observations.Project(definition);
                    MutationResultEvidence result = new(trial, document, status, Hash(report), observations.Baseline,
                        observations.Mutants);
                    return (report, result.Encode());
                }, execute, invocation, ct);
    }

    internal static Task<int> RunQueueAsync(string reportPath, QueueMutationDefinitionEvidence definition,
        QueueMutationObservations observations, Func<CampaignTrialEvidence, Task<int>> execute, CancellationToken ct,
        Invocation? invocation = null)
    {
        return definition.CatalogSha256 is null || definition.SourceTextSha256 is null
            ? throw new InvalidDataException("Fresh queue mutation admission requires catalog and source identities.")
            : RunCoreAsync(reportPath, DocumentCodec.QueueMutationDefinitionCapnp, definition.Encode(),
                (trial, document, status) =>
                {
                    if (observations.Results.Count == 0 && observations.CompileFailure is null)
                    {
                        return null;
                    }

                    byte[] report = QueueMutationObservations.Project(definition, observations.Results);
                    QueueMutationResultEvidence result = new(trial, document, status, Hash(report),
                        observations.Results, observations.CompileFailure);
                    return (report, result.Encode());
                }, execute, invocation, ct);
    }

    internal static Task<int> RunWeakMemoryAsync(string reportPath, WeakMemoryDefinitionEvidence definition,
        WeakMemoryObservations observations,
        Func<CampaignTrialEvidence, Task<int>> execute,
        CancellationToken ct, Invocation? invocation = null) =>
        definition.Plan.Count == 0
            ? throw new InvalidDataException("Fresh weak-memory admission requires a plan.")
            : RunCoreAsync(reportPath, DocumentCodec.WeakMemoryDefinitionCapnp, definition.Encode(),
                (trial, document, status) =>
                {
                    if (!observations.HasEvidence)
                    {
                        return null;
                    }

                    byte[] report = observations.Project(definition);
                    WeakMemoryResultEvidence result = observations.Result(trial, document, status, Hash(report));
                    result.VerifyPlan(definition, historical: false);
                    WeakMemoryNativeDocuments.VerifySelection(definition,
                        result);
                    return (report, result.Encode());
                }, execute, invocation, ct);

    private static async Task<int> RunCoreAsync(string reportPath, DocumentCodec definitionCodec,
        byte[] definitionFrame,
        Func<string, string, string, (byte[] Projection, byte[] Frame)?> complete,
        Func<CampaignTrialEvidence, Task<int>> execute, Invocation? invocation, CancellationToken ct)
    {
        bool queue = definitionCodec == DocumentCodec.QueueMutationDefinitionCapnp;
        bool weakMemory = definitionCodec == DocumentCodec.WeakMemoryDefinitionCapnp;
        string campaign = weakMemory ? "weak-memory" : "mutation";
        DocumentCodec resultCodec = weakMemory ? DocumentCodec.WeakMemoryResultCapnp
            : queue ? DocumentCodec.QueueMutationResultCapnp : DocumentCodec.MutationResultCapnp;
        reportPath = Path.GetFullPath(reportPath);
        string output = Path.GetDirectoryName(reportPath)!;
        string root = Path.Combine(output, CampaignTerminalEvidence.DirectoryName);
        Action<string>? guard = invocation?.Guard;
        if (string.Equals(Path.GetFileName(reportPath), "campaign-completion.json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Report cannot overwrite campaign completion.", nameof(reportPath));
        }

        using FileStream? lease = invocation?.Existing is null
            ? CampaignRecovery.OpenLease(output, guard, create: true)
            : null;
        Guid id = invocation?.Existing is { } existing ? Guid.ParseExact(existing.Id, "N") : Guid.NewGuid();
        string trial = id.ToString("N");
        string store = CampaignEvidenceDocuments.TrialStorePath(output, trial);
        CampaignTrialEvidence trials;
        DateTimeOffset started;
        string definitionId;
        string definitionBlob;
        if (invocation?.Existing is { } snapshot)
        {
            if (snapshot.Admission.GetValueOrDefault("inputs") != invocation.Fingerprint ||
                snapshot.Admission.GetValueOrDefault("definitionBlobId") != Hash(definitionFrame))
            {
                throw new InvalidDataException(
                    "Execution inputs or typed definition changed since campaign admission.");
            }

            trials = snapshot.Reopen(guard);
            started = snapshot.Started;
            definitionId = snapshot.Admission["definitionDocumentId"]!;
            definitionBlob = snapshot.Admission["definitionBlobId"]!;
        }
        else
        {
            string authority = CampaignRecovery.Guard(Path.Combine(root, CampaignTerminalEvidence.FileName), guard);
            string projection = CampaignRecovery.Guard(Path.Combine(output, "campaign-completion.json"), guard);
            _ = CampaignRecovery.Guard(reportPath, guard);
            _ = CampaignRecovery.Guard(reportPath + ".tmp", guard);
            started = DateTimeOffset.UtcNow;
            DocumentDescriptor admitted = await CampaignEvidenceDocuments.PublishAsync(store, definitionFrame,
                definitionCodec,
                "definition", guard, ct);
            definitionId = admitted.Id.Value;
            definitionBlob = admitted.Blob.Value;
            Dictionary<string, string?> admission = new(StringComparer.Ordinal)
            {
                ["definitionDocumentId"] = definitionId,
                ["definitionBlobId"] = definitionBlob
            };
            if (invocation is not null)
            {
                admission["recoveryVersion"] = "1";
                admission["startedUtc"] = started.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                admission["kind"] = queue ? "queue-mutation" : campaign;
                admission["inputs"] = invocation.Fingerprint;
            }

            await CampaignRecovery.ActivateAsync(output, trial, guard, ct);
            File.Delete(authority);
            DurableByteWriter.SyncDeploymentDirectory(root);
            File.Delete(projection);
            File.Delete(reportPath);
            DurableByteWriter.SyncDeploymentDirectory(output);
            trials = CampaignTrialEvidence.Begin(output, campaign, reportPath, admission, guard, id);
            Console.WriteLine($"Campaign trial: {trial} ({output})");
            await RecoveryFaults.HitAsync("campaign-after-admission", null, ct);
        }

        int code = await execute(trials);
        trials.RequireConsumed();
        string status = code == 0 ? "succeeded" : "failed";
        if (complete(trial, definitionId, status) is { } result)
        {
            DocumentDescriptor retained = await CampaignEvidenceDocuments.PublishAsync(store, result.Frame, resultCodec,
                "result", guard, CancellationToken.None);
            await RecoveryFaults.HitAsync("campaign-after-result", null, CancellationToken.None);
            CampaignTerminalEvidence terminal = new(campaign, Path.GetFileName(reportPath), Hash(result.Projection),
                started, DateTimeOffset.UtcNow, status)
            {
                IsQueueMutation = queue,
                DefinitionDocumentId = definitionId,
                DefinitionBlobId = definitionBlob,
                ResultDocumentId = retained.Id.Value,
                ResultBlobId = retained.Blob.Value
            };
            terminal = await trials.SealAsync(terminal);
            await CampaignRecovery.PublishCompletionAsync(output, terminal, result.Projection, guard,
                CancellationToken.None);
        }

        return code;
    }

    internal static async Task<(CampaignTerminalEvidence, byte[])> RecoverResultAsync(string run,
        CampaignTrialEvidence.Snapshot trial, object definition, DocumentDescriptor descriptor,
        CampaignTerminalEvidence? terminal, Action<string>? guard, CancellationToken ct)
    {
        string store = CampaignEvidenceDocuments.TrialStorePath(run, trial.Id);
        CampaignDocumentBinding binding = new(descriptor.Id, descriptor.Blob, descriptor.Codec);
        (string id, string definitionId, string status, string hash, byte[] projection) = definition switch
        {
            QueueMutationDefinitionEvidence queue => await CampaignEvidenceDocuments.ReadAsync(store, "result", binding,
                bytes =>
                {
                    QueueMutationResultEvidence result = QueueMutationResultEvidence.Decode(bytes);
                    byte[] json = QueueMutationObservations.Project(queue, result.Observations);
                    return (result.TrialJournal, result.DefinitionDocumentId, result.Status, result.ReportSha256,
                        Hash(json) == result.ReportSha256
                            ? json
                            : QueueMutationObservations.Project(queue, result.Observations, "\r\n"));
                }, guard, ct),
            MutationDefinitionEvidence mutation => await CampaignEvidenceDocuments.ReadAsync(store, "result", binding,
                bytes =>
                {
                    MutationResultEvidence result = MutationResultEvidence.Decode(bytes);
                    MutationObservations observed = new();
                    observed.Baseline.AddRange(result.Baseline);
                    observed.Mutants.AddRange(result.Mutants);
                    return (result.TrialJournal, result.DefinitionDocumentId, result.Status, result.ReportSha256,
                        observed.Project(mutation));
                }, guard, ct),
            WeakMemoryDefinitionEvidence weak => await CampaignEvidenceDocuments.ReadAsync(store, "result", binding,
                bytes =>
                {
                    WeakMemoryResultEvidence result = WeakMemoryResultEvidence.Decode(bytes);
                    result.VerifyPlan(weak, historical: terminal?.HistoricalTerminalSha256 is not null);
                    WeakMemoryNativeDocuments.VerifySelection(weak, result);
                    byte[] json = WeakMemoryObservations.Project(weak, result);
                    return (result.TrialJournal, result.DefinitionDocumentId, result.Status, result.ReportSha256,
                        Hash(json) == result.ReportSha256
                            ? json
                            : WeakMemoryObservations.Project(weak, result, "\r\n"));
                }, guard, ct),
            _ => throw new InvalidDataException("Unexpected retained mutation result.")
        };
        if (id != trial.Id || definitionId !=
            (trial.Admission.GetValueOrDefault("definitionDocumentId") ?? terminal?.DefinitionDocumentId) ||
            Hash(projection) != hash ||
            (terminal is not null && (status != terminal.Status || hash != terminal.ReportSha256)))
        {
            throw new InvalidDataException(
                "Retained result differs from the selected trial or its admitted definition.");
        }

        if (terminal is null)
        {
            if (!trial.CanResume)
            {
                throw new InvalidDataException("An older trial with a published result lacks recovery admission.");
            }

            terminal = await trial.Reopen(guard).SealAsync(new(trial.Admission["campaign"]!, trial.Admission["report"]!,
                hash,
                trial.Started, DateTimeOffset.UtcNow, status)
            {
                IsQueueMutation = definition is QueueMutationDefinitionEvidence,
                DefinitionDocumentId = definitionId,
                DefinitionBlobId = trial.Admission["definitionBlobId"],
                ResultDocumentId = descriptor.Id.Value,
                ResultBlobId = descriptor.Blob.Value
            });
        }
        else
        {
            await CampaignTrialEvidence.VerifyAsync(run, terminal, guard, ct);
        }

        return (terminal, projection);
    }

    internal static string Hash(ReadOnlySpan<byte> bytes) => CampaignEvidenceHash.Hash(bytes);
}