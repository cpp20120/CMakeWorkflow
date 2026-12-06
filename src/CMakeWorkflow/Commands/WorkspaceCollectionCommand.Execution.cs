using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Commands;

internal static partial class WorkspaceCollectionCommand
{
    private static Task<int> ExecuteExecutionAsync(WorkspaceCatalog catalog, string[] args, CancellationToken ct) => args switch
    {
        ["migrate", "--offline"] => Task.FromResult(MigrateExecution(catalog, ct)),
        ["inspect" or "status" or "receipt", string operation] => Task.FromResult(WriteExecution(catalog.InspectCollectionExecution(
            new(WorkspaceIdentity.Parse(operation))), requireCompletion: args[0] == "receipt")),
        ["unit", string operation, string position] => Task.FromResult(Write(catalog.InspectCollectionExecutionUnit(
            new(WorkspaceIdentity.Parse(operation)), int.Parse(position, NumberStyles.None, CultureInfo.InvariantCulture)),
            WorkspaceCollectionExecutionJson.Default.CollectionUnitReceipt)),
        ["reconcile" or "resume" or "abandon", string operation, "--offline"] => ResumeExecutionAsync(catalog, new(WorkspaceIdentity.Parse(operation)),
            args[0], ct),
        _ => Task.FromResult(CliUsage.Write())
    };

    private static int MigrateExecution(WorkspaceCatalog catalog, CancellationToken ct)
    {
        catalog.UpgradeCollectionExecution(ct);
        return Write(new MigrateProjection(4), WorkspaceRetentionJson.Default.MigrateProjection);
    }

    private static async Task<int> ApplyExecutionAsync(WorkspaceCatalog catalog, string path, string sha, CollectionExecutionId id,
        Guid? approvalId, CancellationToken ct)
    {
        byte[] frame = await ReadAsync(path, ct);
        if (WorkspaceIdentity.Digest(frame) != WorkspaceIdentity.RequireDigest(sha))
        {
            throw new InvalidDataException("Collection execution plan digest does not match the reviewed bytes.");
        }

        CollectionPlan plan = CollectionPlan.Decode(frame);
        CollectionExecutionRecord? existing = catalog.ReadCollectionExecution(id, recover: true);
        CollectionReceipt? approval = existing?.Intent.Request.Approval ?? (approvalId is { } operation
            ? catalog.FindCollectionReceipt(operation) : catalog.FindCollectionApproval(sha));
        if (approval is null || approval.Principal is null || approval.PlanSha256 != sha || approval.Catalog != plan.Catalog ||
            (approvalId is { } expected && expected != approval.Operation))
        {
            throw new InvalidOperationException("Collection execution requires the matching review approval.");
        }
        CollectionExecutionRequest request = new(id, sha, approval);
        return existing is null || request == existing.Intent.Request
            ? await ExecuteFencedAsync(catalog, plan, frame, request, existing, "resume", ct)
            : throw new InvalidOperationException("The execution operation already binds a different reviewed plan or approval.");
    }

    private static async Task<int> ResumeExecutionAsync(WorkspaceCatalog catalog, CollectionExecutionId id, string action, CancellationToken ct)
    {
        CollectionExecutionRecord existing = catalog.ReadCollectionExecution(id, recover: true) ??
            throw new KeyNotFoundException("Collection execution is not admitted.");
        return await ExecuteFencedAsync(catalog, existing.Plan, existing.Plan.Encode(), existing.Intent.Request, existing, action, ct);
    }

    private static async Task<int> ExecuteFencedAsync(WorkspaceCatalog catalog, CollectionPlan plan, byte[] frame,
        CollectionExecutionRequest request, CollectionExecutionRecord? existing, string action, CancellationToken ct)
    {
        bool reconcile = action == "reconcile";
        if (existing?.Progress.State is CollectionExecutionState.Completed or CollectionExecutionState.Abandoned)
        {
            return WriteExecution(existing.Receipt);
        }

        CollectionExecutionFence? openingFence = existing is null ? null : new(existing);
        int result = 1;
        bool entered = false;
        _ = await WorkspaceGraphInspection.InspectFencedCollectionAsync(catalog, plan.Scope.Workspaces, plan.Budget, openingFence, async snapshot =>
        {
            entered = true;
            CollectionExecutionRecord? execution = catalog.ReadCollectionExecution(request.Id);
            bool alreadyAdmitted = execution is not null;
            DateTimeOffset validationTime = TimeProvider.System.GetUtcNow();
            if (execution is not null && execution.Intent.Request != request)
            {
                throw new InvalidOperationException("The operation already binds a different collection execution.");
            }
            if (execution?.Progress.State is CollectionExecutionState.Completed or CollectionExecutionState.Abandoned)
            {
                result = WriteExecution(execution.Receipt);
                return;
            }

            ObservationOptions options = new(plan.Scope, plan.Budget, plan.MaxCandidates);
            if (execution is null)
            {
                Observation fresh = ObserveCoordinated(snapshot, options, ct);
                validationTime = fresh.Evaluation.EvaluatedUtc;
                CollectionValidationState validation = ValidateObservation(plan, frame, fresh, ct);
                if (validation != CollectionValidationState.Valid)
                {
                    result = WriteValidation(request.PlanSha256, validation, fresh.Graph.Generation, fresh.Evaluation.EvaluatedUtc);
                    return;
                }
                CollectionGraphProgress proof = CollectionGraphProgress.Observe(snapshot.Graph, plan, ct);
                execution = await catalog.AdmitCollectionExecutionAsync(plan, new(request, proof.ToIntent()), ct);
            }

            CollectionExecutionFence fence = new(execution);
            if (action == "abandon" || execution.Progress.State == CollectionExecutionState.Abandoning)
            {
                if (!fence.Covers(snapshot.Graph.Scope))
                {
                    result = WriteReconciliation(execution, false, "Cannot release maintenance checkpoints outside the held storage leases.");
                    return;
                }
                if (reconcile)
                {
                    result = WriteReconciliation(execution, true, "Only abandonment cleanup remains.");
                    return;
                }
                if (execution.Progress.State != CollectionExecutionState.Abandoning)
                {
                    execution = await catalog.UpdateCollectionExecutionAsync(execution,
                        execution.Progress with
                        {
                            State = CollectionExecutionState.Abandoning,
                            Detail = "Execution abandoned. The current unit may have unreceipted native effects."
                        },
                        "abandon", CancellationToken.None);
                }
                fence.Clear();
                execution = await catalog.UpdateCollectionExecutionAsync(execution, execution.Progress with { State = CollectionExecutionState.Abandoned },
                    "abandoned-receipt", CancellationToken.None);
                result = WriteExecution(execution.Receipt);
                return;
            }

            bool finishing = execution.Progress.Position == plan.Effects.Length;
            bool bindingsMatch = snapshot.Graph.Scope is { } scope && plan.Bindings.SequenceEqual(CollectionPlan.ObserveBindings(scope, plan.Scope));
            if (!bindingsMatch)
            {
                result = WriteReconciliation(execution, false, "Collection domain bindings changed.");
                return;
            }

            CollectionNativeProgress native = CollectionNativeProgress.Intact;
            if (alreadyAdmitted && !finishing)
            {
                Observation recovery = ObserveCoordinated(snapshot, options with { Scope = plan.Scope with { Family = null } }, ct);
                validationTime = recovery.Evaluation.EvaluatedUtc;
                string? failure = CheckRecovery(execution, recovery, fence.AllInstalled(), out native, ct);
                if (failure is not null)
                {
                    if (!reconcile)
                    {
                        execution = await catalog.UpdateCollectionExecutionAsync(execution,
                            execution.Progress with { State = CollectionExecutionState.Blocked, Detail = failure }, "blocked", CancellationToken.None);
                    }
                    result = WriteReconciliation(execution, false, failure);
                    return;
                }
            }
            if (reconcile)
            {
                result = WriteReconciliation(execution, true, null);
                return;
            }

            CollectionExecutionRecord completed = await RunExecutionAsync(catalog, execution, snapshot.Graph.Scope!, fence, native, validationTime, ct);
            result = WriteExecution(completed.Receipt, requireCompletion: true);
        }, ct);
        return entered ? result : WriteValidation(request.PlanSha256, CollectionValidationState.OfflineLeaseUnavailable);
    }

    private static string? CheckRecovery(CollectionExecutionRecord execution, Observation observed, bool fenced,
        out CollectionNativeProgress native, CancellationToken ct)
    {
        native = CollectionNativeProgress.Intact;
        CollectionPlan plan = execution.Plan;
        CollectionExecutionProgress progress = execution.Progress;
        if (observed.Readiness != CollectionReadiness.Ready || observed.Graph.Scope is not { } scope ||
            !plan.Workspaces.SequenceEqual(Revisions(scope)) || observed.Evaluation.EvaluatedUtc < plan.EvaluatedUtc ||
            observed.Evaluation.Inventory?.Sha256 != plan.RetentionSha256 ||
            (!fenced && (progress.Position != 0 || progress.Phase != CollectionUnitProgress.Pending)))
        {
            return "Collection timing, retention, coverage or execution fencing could not be established.";
        }
        CollectionGraphProgress graph = CollectionGraphProgress.Observe(observed.Graph, plan, ct);
        if (!graph.IsExpected(execution, fenced))
        {
            return "Native or reference inventory differs from the original plan and the recorded execution progress.";
        }
        CollectionMemberProof currentMembers = graph.Units[progress.Position];
        if (currentMembers.Blob is null)
        {
            native = CollectionNativeProgress.BlobAbsent;
        }
        else if (currentMembers.Descriptors is null)
        {
            native = CollectionNativeProgress.DescriptorsAbsent;
        }
        Dictionary<ResourceIdentity, CollectionEffect> eligible = observed.Planning.Effects.ToDictionary(static effect => effect.Unit.Blob);
        for (int i = progress.Position; i < plan.Effects.Length; i++)
        {
            if (i == progress.Position && native == CollectionNativeProgress.BlobAbsent)
            {
                continue;
            }

            CollectionUnit expected = plan.Effects[i].Unit;
            bool descriptorsAbsent = graph.Units[i].Descriptors is null;
            ImmutableArray<ResourceIdentity> descriptors = descriptorsAbsent ? [] : expected.Descriptors;
            if (!eligible.TryGetValue(expected.Blob, out CollectionEffect? current) || current.Unit.ByteLength != expected.ByteLength ||
                !current.Unit.Descriptors.SequenceEqual(descriptors))
            {
                return "A remaining reviewed unit is no longer eligible.";
            }
        }
        return null;
    }

    private static async Task<CollectionExecutionRecord> RunExecutionAsync(WorkspaceCatalog catalog, CollectionExecutionRecord execution,
        GraphInspectionScope scope, CollectionExecutionFence fence, CollectionNativeProgress native, DateTimeOffset validationTime, CancellationToken ct)
    {
        Dictionary<StorageDomainId, WorkspaceStorageDomain> domains = scope.Bindings.Select(static binding => binding.Domain)
            .DistinctBy(static domain => domain.Id).ToDictionary(static domain => domain.Id);
        CollectionPlan plan = execution.Plan;
        Dictionary<ResourceIdentity, int> positions = plan.Effects.Select((effect, index) => (effect.Unit.Blob, index))
            .ToDictionary(static item => item.Blob, static item => item.index);
        try
        {
            if (execution.Progress.Position < plan.Effects.Length)
            {
                await fence.InstallAsync(ct);
            }
            while (execution.Progress.Position < plan.Effects.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (TimeProvider.System.GetUtcNow() < validationTime)
                {
                    return await catalog.UpdateCollectionExecutionAsync(execution, execution.Progress with
                    {
                        State = CollectionExecutionState.Blocked,
                        Detail = "The clock moved backwards during fenced execution."
                    }, "blocked", CancellationToken.None);
                }
                int position = execution.Progress.Position;
                CollectionEffect effect = plan.Effects[position];
                if (effect.After.Any(dependency => positions[dependency] >= position))
                {
                    throw new InvalidDataException("A required effect predecessor has not completed.");
                }

                WorkspaceStorageDomain domain = domains[effect.Unit.Blob.Domain];
                if (execution.Progress.Phase == CollectionUnitProgress.Pending)
                {
                    execution = await UpdateAsync(CollectionUnitProgress.IntentCommitted, position, "unit-intent");
                }
                if (execution.Progress.Phase == CollectionUnitProgress.IntentCommitted)
                {
                    await DocumentStore.PruneCollectionUnitAsync(domain, effect.Unit, native == CollectionNativeProgress.DescriptorsAbsent,
                        catalog.HitCollectionExecutionAsync);
                    execution = await UpdateAsync(CollectionUnitProgress.DescriptorsPruned, position, "descriptor-progress");
                }
                await DocumentStore.ReclaimCollectionBlobAsync(domain, effect.Unit, native == CollectionNativeProgress.BlobAbsent,
                    catalog.HitCollectionExecutionAsync);
                native = CollectionNativeProgress.Intact;
                execution = await UpdateAsync(CollectionUnitProgress.Pending, position + 1, "unit-receipt");
            }

            fence.Clear();
            return await catalog.UpdateCollectionExecutionAsync(execution, new(plan.Effects.Length, CollectionUnitProgress.Pending,
                CollectionExecutionState.Completed), "terminal-receipt", CancellationToken.None);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await catalog.UpdateCollectionExecutionAsync(execution, execution.Progress with { State = CollectionExecutionState.Cancelled },
                "cancellation", CancellationToken.None);
        }

        Task<CollectionExecutionRecord> UpdateAsync(CollectionUnitProgress phase, int position, string boundary) =>
            catalog.UpdateCollectionExecutionAsync(execution, new(position, phase, CollectionExecutionState.Executing), boundary, CancellationToken.None);
    }

    private static int WriteExecution(CollectionExecutionReceipt receipt, bool requireCompletion = false)
    {
        _ = Write(receipt, WorkspaceCollectionExecutionJson.Default.CollectionExecutionReceipt);
        return !requireCompletion || !receipt.RecoveryRequired ? 0 : 1;
    }

    private static int WriteReconciliation(CollectionExecutionRecord execution, bool canResume, string? detail)
    {
        CollectionExecutionReconciliation projection = new(execution.Receipt, canResume, detail);
        _ = Write(projection, WorkspaceCollectionExecutionJson.Default.CollectionExecutionReconciliation);
        return canResume ? 0 : 1;
    }
}

internal enum CollectionNativeProgress { Intact, DescriptorsAbsent, BlobAbsent }

internal sealed record CollectionExecutionReconciliation(CollectionExecutionReceipt Execution, bool CanResume, string? Detail);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CollectionExecutionReceipt))]
[JsonSerializable(typeof(CollectionUnitReceipt))]
[JsonSerializable(typeof(CollectionExecutionReconciliation))]
internal sealed partial class WorkspaceCollectionExecutionJson : JsonSerializerContext;
