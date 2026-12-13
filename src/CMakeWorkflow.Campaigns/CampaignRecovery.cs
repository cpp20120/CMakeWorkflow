using System.Text;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.Campaigns.Mutation;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns;

internal static class CampaignRecovery
{
    private sealed record Retained(
        CampaignRecoveryStatus Status,
        CampaignTrialEvidence.Snapshot Trial,
        object Definition,
        CampaignTerminalEvidence? Terminal,
        byte[]? Projection);

    internal static string Guard(string path, Action<string>? guard)
    {
        guard?.Invoke(path);
        ArtifactStoreFiles.RequireUnredirected(path);
        return path;
    }

    private static string Root(string run) => Path.Combine(run, CampaignTerminalEvidence.DirectoryName);
    private static string Active(string run) => Path.Combine(Root(run), "active-trial");

    internal static FileStream OpenLease(string run, Action<string>? guard, bool create)
    {
        string root = Guard(Root(run), guard);
        if (create)
        {
            _ = Directory.CreateDirectory(root);
        }

        return File.Open(Guard(Path.Combine(root, ".lock"), guard), create ? FileMode.OpenOrCreate : FileMode.Open,
            FileAccess.ReadWrite, FileShare.None);
    }

    internal static Task ActivateAsync(string run, string id, Action<string>? guard, CancellationToken ct) =>
        WriteAsync(Active(run), Encoding.ASCII.GetBytes(id), guard, ct);

    internal static Task WriteAsync(string path, ReadOnlyMemory<byte> data, Action<string>? guard, CancellationToken ct)
    {
        _ = Guard(path, guard);
        _ = Guard(path + ".tmp", guard);
        return DurableByteWriter.WriteAsync(path, data, ct);
    }

    internal static async Task PublishCompletionAsync(string run, CampaignTerminalEvidence terminal, byte[] projection,
        Action<string>? guard, CancellationToken ct)
    {
        string authority = Guard(Path.Combine(Root(run), CampaignTerminalEvidence.FileName), guard);
        byte[] frame = terminal.Encode();
        if (terminal.TrialJournal is { } id)
        {
            string retained = Path.Combine(CampaignTrialEvidence.TrialDirectory(run, id),
                CampaignTerminalEvidence.FileName);
            await WriteExactAsync(retained, frame, guard, ct);
        }

        await WriteExactAsync(authority, frame, guard, ct);
        await RecoveryFaults.HitAsync("campaign-after-terminal", null, ct);
        await WriteAsync(Path.Combine(run, terminal.Report), projection, guard, ct);
        if (terminal.Campaign != "fuzz")
        {
            CampaignCompletion completion = new(2, terminal.Campaign, terminal.Report, terminal.ReportSha256,
                terminal.StartedAt, terminal.FinishedAt, terminal.Status);
            string json = JsonSerializer.Serialize(completion, CampaignCompletionJson.Default.CampaignCompletion) +
                          "\n";
            await WriteAsync(Path.Combine(run, "campaign-completion.json"), Encoding.UTF8.GetBytes(json), guard, ct);
        }
    }

    private static async Task WriteExactAsync(string path, byte[] bytes, Action<string>? guard, CancellationToken ct)
    {
        if (File.Exists(Guard(path, guard)))
        {
            if (!(await File.ReadAllBytesAsync(path, ct)).AsSpan().SequenceEqual(bytes))
            {
                throw new InvalidDataException($"Campaign completion conflicts with retained evidence: {path}");
            }
        }
        else
        {
            await WriteAsync(path, bytes, guard, ct);
        }
    }

    internal static async Task<CampaignRecoveryStatus> InspectAsync(CampaignRecoveryRequest request,
        Action<string>? guard,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            Retained retained = await ReadAsync(Path.GetFullPath(request.RunDirectory), request.TrialId, guard, ct);
            return retained.Status;
        }
        catch (Exception error) when (IsEvidenceError(error))
        {
            return Invalid(request, error.Message);
        }
    }

    internal static async Task<CampaignRecoveryStatus> ResumeAsync(CampaignRecoveryRequest request,
        Action<string>? guard,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        string run = Path.GetFullPath(request.RunDirectory);
        try
        {
            using FileStream lease = OpenLease(run, guard, create: false);
            Retained retained = await ReadAsync(run, request.TrialId, guard, ct);
            string active = Guard(Active(run), guard);
            if (!File.Exists(active) || await File.ReadAllTextAsync(active, ct) != request.TrialId)
            {
                return retained.Status with
                {
                    Action = CampaignRecoveryAction.PreserveForReconciliation,
                    Reason = "The selected trial no longer owns publication in this run directory."
                };
            }

            if (retained.Status.Action is CampaignRecoveryAction.PreserveForReconciliation
                or CampaignRecoveryAction.RepairEvidence)
            {
                return retained.Status;
            }

            if (retained.Terminal is { } terminal && retained.Projection is { } projection)
            {
                await PublishCompletionAsync(run, terminal, projection, guard, ct);
                if (terminal.Campaign == "fuzz")
                {
                    await FuzzRunCampaign.RestoreCorpusProjectionsAsync(run, terminal, guard, ct);
                }
            }
            else if (retained.Definition is FuzzDefinition fuzz)
            {
                await FuzzRunCampaign.ContinueAsync(run, fuzz, retained.Trial, guard, ct);
            }
            else
            {
                string report = Guard(Path.Combine(run, retained.Trial.Admission["report"]!), guard);
                _ = await CampaignService.ContinueMutationAsync(retained.Definition, report, retained.Trial, guard, ct);
            }

            return (await ReadAsync(run, request.TrialId, guard, ct)).Status;
        }
        catch (Exception error) when (IsEvidenceError(error))
        {
            return Invalid(request, error.Message);
        }
    }

    private static bool IsEvidenceError(Exception error) => error is InvalidDataException or IOException or
        UnauthorizedAccessException or FormatException or ArgumentException or Microsoft.Data.Sqlite.SqliteException;

    private static CampaignRecoveryStatus Invalid(CampaignRecoveryRequest request, string reason) =>
        new(request.TrialId, null, CampaignRecoveryState.InvalidEvidence, CampaignRecoveryAction.RepairEvidence,
            null, [request.RunDirectory], reason);

    private static async Task<Retained> ReadAsync(string run, string id, Action<string>? guard, CancellationToken ct)
    {
        CampaignTrialEvidence.Snapshot trial = await CampaignTrialEvidence.InspectAsync(run, id, guard, ct);
        string campaign = trial.Admission["campaign"] ?? throw new InvalidDataException("Campaign kind is absent.");
        string kind = trial.Admission.GetValueOrDefault("kind") ?? campaign;
        string report = trial.Admission["report"]!;
        string mainPath = Guard(Path.Combine(Root(run), CampaignTerminalEvidence.FileName), guard);
        string trialPath = Guard(Path.Combine(trial.Directory, CampaignTerminalEvidence.FileName), guard);
        CampaignTerminalEvidence? current = await ReadTerminalAsync(mainPath, ct);
        CampaignTerminalEvidence? terminal = await ReadTerminalAsync(trialPath, ct);
        if (terminal is not null &&
            (terminal.TrialJournal != id || (current?.TrialJournal == id && current != terminal)))
        {
            throw new InvalidDataException("Campaign completion conflicts with the selected trial.");
        }

        terminal ??= current?.TrialJournal == id ? current : null;
        if (terminal?.IsQueueMutation == true)
        {
            kind = "queue-mutation";
        }

        (DocumentCodec definitionCodec, DocumentCodec resultCodec) = kind switch
        {
            "mutation" => (DocumentCodec.MutationDefinitionCapnp, DocumentCodec.MutationResultCapnp),
            "queue-mutation" => (DocumentCodec.QueueMutationDefinitionCapnp, DocumentCodec.QueueMutationResultCapnp),
            "weak-memory" => (DocumentCodec.WeakMemoryDefinitionCapnp, DocumentCodec.WeakMemoryResultCapnp),
            "fuzz" => (DocumentCodec.FuzzDefinitionCapnp, DocumentCodec.FuzzResultCapnp),
            _ => throw new InvalidDataException("Unsupported campaign trial kind.")
        };
        string store = campaign == "fuzz"
            ? FuzzRunDocuments.StorePath(run)
            : CampaignEvidenceDocuments.TrialStorePath(run, id);
        string definitionId = trial.Admission.GetValueOrDefault("definitionDocumentId") ??
                              terminal?.DefinitionDocumentId ??
                              throw new InvalidDataException("The selected trial has no typed definition.");
        string definitionBlob = trial.Admission.GetValueOrDefault("definitionBlobId") ?? terminal?.DefinitionBlobId ??
            throw new InvalidDataException("The selected trial has no typed definition payload.");
        CampaignDocumentBinding definitionBinding =
            CampaignDocumentBinding.Parse(definitionId, definitionBlob, definitionCodec);
        object definition = await CampaignEvidenceDocuments.ReadAsync<object>(store, "definition", definitionBinding,
            bytes => kind switch
            {
                "mutation" => MutationDefinitionEvidence.Decode(bytes),
                "queue-mutation" => QueueMutationDefinitionEvidence.Decode(bytes),
                "weak-memory" => WeakMemoryDefinitionEvidence.Decode(bytes),
                _ => FuzzDefinition.Decode(bytes)
            }, guard, ct);
        List<string> evidence =
        [
            Path.Combine(trial.Directory, OrderedCommandJournal.NamespaceName, "journal.sqlite"),
            CampaignEvidenceDocuments.BlobPath(store, definitionBinding.Blob)
        ];
        DocumentDescriptor? result =
            await CampaignEvidenceDocuments.ResolveAsync(store, "result", resultCodec, guard, ct);
        if (terminal is not null && (result is null || terminal.ResultDocumentId != result.Id.Value ||
                                     terminal.ResultBlobId != result.Blob.Value || terminal.Report != report ||
                                     terminal.Campaign != campaign))
        {
            throw new InvalidDataException(
                "Terminal evidence is missing its original result or conflicts with trial admission.");
        }

        if (result is not null)
        {
            evidence.Add(CampaignEvidenceDocuments.BlobPath(store, result.Blob));
            if (terminal is null && trial.Commands.Any(command => command.Outcome is null))
            {
                throw new InvalidDataException("A result was published for a trial with unresolved command intent.");
            }

            bool committed = terminal is not null;
            (terminal, byte[] projection) = definition is FuzzDefinition fuzz
                ? await FuzzRunCampaign.RecoverResultAsync(run, trial, fuzz, result, terminal, guard, ct)
                : await MutationNativeRun.RecoverResultAsync(run, trial, definition, result, terminal, guard, ct);
            CampaignRecoveryState state =
                committed ? CampaignRecoveryState.Terminal : CampaignRecoveryState.PublishedResult;
            CampaignRecoveryAction action = committed
                ? CampaignRecoveryAction.RestoreProjection
                : CampaignRecoveryAction.PublishCompletion;
            if (committed)
            {
                evidence.Add(File.Exists(trialPath) ? trialPath : mainPath);
            }

            return new(new(id, kind, state, action, null, evidence, null, terminal.Status), trial, definition, terminal,
                projection);
        }

        OrderedCommandJournal.Entry? last = trial.Commands.Count == 0 ? null : trial.Commands[^1];
        if (last is { RecoveryState: CampaignRecoveryState.UnknownExternalOutcome } unknown)
        {
            evidence.Add(Path.Combine(trial.Directory, "logs"));
            if (campaign == "fuzz")
            {
                evidence.Add(Path.Combine(run, "corpus"));
                evidence.Add(Path.Combine(run, "artifacts"));
            }

            return new(new(id, kind, CampaignRecoveryState.UnknownExternalOutcome,
                    CampaignRecoveryAction.PreserveForReconciliation,
                    unknown.Intent.Label, evidence, "Dispatch intent committed without a verified external outcome."),
                trial, definition, null, null);
        }

        string operation = last?.Intent.Label ?? "trial-00000001";
        CampaignRecoveryState incomplete = trial.Commands.Count == 0
            ? CampaignRecoveryState.Admitted
            : CampaignRecoveryState.CommittedOutcome;
        if (definition is FuzzDefinition && await FuzzRunCampaign.HasPartialEvidenceAsync(run, trial, guard, ct))
        {
            incomplete = CampaignRecoveryState.PartialDomainEvidence;
        }

        return new(new(id, kind, incomplete,
                trial.CanResume
                    ? CampaignRecoveryAction.VerifyAndContinue
                    : CampaignRecoveryAction.PreserveForReconciliation,
                operation, evidence, trial.CanResume ? null : "This admission predates retained execution inputs."),
            trial,
            definition, null, null);
    }

    private static async Task<CampaignTerminalEvidence?> ReadTerminalAsync(string path, CancellationToken ct) =>
        File.Exists(path) ? CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(path, ct)) : null;
}