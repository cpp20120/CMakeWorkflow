using System.Collections.Immutable;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Developer.Workspaces;

internal static partial class WorkspaceCollectionService
{
    internal static async Task<CollectionExecutionOutcome> ApplyExecutionAsync(WorkspaceCatalog catalog, string path,
        string sha, CollectionExecutionId id,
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
            ? catalog.FindCollectionReceipt(operation)
            : catalog.FindCollectionApproval(sha));
        if (approval is null || approval.Principal is null || approval.PlanSha256 != sha ||
            approval.Catalog != plan.Catalog ||
            (approvalId is { } expected && expected != approval.Operation))
        {
            throw new InvalidOperationException("Collection execution requires the matching review approval.");
        }

        CollectionExecutionRequest request = new(id, sha, approval);
        return existing is null || request == existing.Intent.Request
            ? await ExecuteFencedAsync(catalog, plan, frame, request, existing, "resume", ct)
            : throw new InvalidOperationException(
                "The execution operation already binds a different reviewed plan or approval.");
    }

    internal static async Task<CollectionExecutionOutcome> ResumeExecutionAsync(WorkspaceCatalog catalog,
        CollectionExecutionId id, string action, CancellationToken ct)
    {
        CollectionExecutionRecord existing = catalog.ReadCollectionExecution(id, recover: true) ??
                                             throw new KeyNotFoundException("Collection execution is not admitted.");
        return await ExecuteFencedAsync(catalog, existing.Plan, existing.Plan.Encode(), existing.Intent.Request,
            existing, action, ct);
    }

    private static async Task<CollectionExecutionOutcome> ExecuteFencedAsync(WorkspaceCatalog catalog,
        CollectionPlan plan, byte[] frame,
        CollectionExecutionRequest request, CollectionExecutionRecord? existing, string action, CancellationToken ct)
    {
        bool reconcile = action == "reconcile";
        if (existing?.Progress.State is CollectionExecutionState.Completed or CollectionExecutionState.Abandoned)
        {
            return ExecutionResult(existing.Receipt);
        }

        CollectionExecutionFence? openingFence = existing is null ? null : new(existing);
        CollectionExecutionOutcome result =
            ValidationResult(request.PlanSha256, CollectionValidationState.OfflineLeaseUnavailable);
        bool entered = false;
        _ = await WorkspaceGraphInspection.InspectFencedCollectionAsync(catalog, plan.Scope.Workspaces, plan.Budget,
            openingFence, async snapshot =>
            {
                entered = true;
                CollectionExecutionRecord? execution = catalog.ReadCollectionExecution(request.Id);
                bool alreadyAdmitted = execution is not null;
                DateTimeOffset validationTime = TimeProvider.System.GetUtcNow();
                if (execution is not null && execution.Intent.Request != request)
                {
                    throw new InvalidOperationException(
                        "The operation already binds a different collection execution.");
                }

                if (execution?.Progress.State is CollectionExecutionState.Completed
                    or CollectionExecutionState.Abandoned)
                {
                    result = ExecutionResult(execution.Receipt);
                    return;
                }

                CollectionObservationOptions options = new(plan.Scope, plan.Budget, plan.MaxCandidates);
                if (execution is null)
                {
                    Observation fresh = ObserveCoordinated(snapshot, options, ct);
                    validationTime = fresh.Evaluation.EvaluatedUtc;
                    CollectionValidationState validation = ValidateObservation(plan, frame, fresh, ct);
                    if (validation != CollectionValidationState.Valid)
                    {
                        result = ValidationResult(request.PlanSha256, validation, fresh.Graph.Generation,
                            fresh.Evaluation.EvaluatedUtc);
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
                        result = ReconciliationResult(execution, false,
                            "Cannot release maintenance checkpoints outside the held storage leases.");
                        return;
                    }

                    if (reconcile)
                    {
                        result = ReconciliationResult(execution, true, "Only abandonment cleanup remains.");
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
                    execution = await catalog.UpdateCollectionExecutionAsync(execution,
                        execution.Progress with { State = CollectionExecutionState.Abandoned },
                        "abandoned-receipt", CancellationToken.None);
                    result = ExecutionResult(execution.Receipt);
                    return;
                }

                bool finishing = execution.Progress.Position == plan.Effects.Length;
                bool bindingsMatch = snapshot.Graph.Scope is { } scope &&
                                     plan.Bindings.SequenceEqual(CollectionPlan.ObserveBindings(scope, plan.Scope));
                if (!bindingsMatch)
                {
                    result = ReconciliationResult(execution, false, "Collection domain bindings changed.");
                    return;
                }

                CollectionNativeProgress native = CollectionNativeProgress.Intact;
                if (alreadyAdmitted && !finishing)
                {
                    Observation recovery = ObserveCoordinated(snapshot,
                        options with { Scope = plan.Scope with { Family = null } }, ct);
                    validationTime = recovery.Evaluation.EvaluatedUtc;
                    string? failure = CheckRecovery(execution, recovery, fence.AllInstalled(), out native, ct);
                    if (failure is not null)
                    {
                        if (!reconcile)
                        {
                            execution = await catalog.UpdateCollectionExecutionAsync(execution,
                                execution.Progress with { State = CollectionExecutionState.Blocked, Detail = failure },
                                "blocked", CancellationToken.None);
                        }

                        result = ReconciliationResult(execution, false, failure);
                        return;
                    }
                }

                if (reconcile)
                {
                    result = ReconciliationResult(execution, true, null);
                    return;
                }

                CollectionExecutionRecord completed = await RunExecutionAsync(catalog, execution, snapshot.Graph.Scope!,
                    fence, native, validationTime, ct);
                result = ExecutionResult(completed.Receipt, requireCompletion: true);
            }, ct);
        return entered
            ? result
            : ValidationResult(request.PlanSha256, CollectionValidationState.OfflineLeaseUnavailable);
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

        Dictionary<ResourceIdentity, CollectionEffect> eligible =
            observed.Planning.Effects.ToDictionary(static effect => effect.Unit.Blob);
        for (int i = progress.Position; i < plan.Effects.Length; i++)
        {
            if (i == progress.Position && native == CollectionNativeProgress.BlobAbsent)
            {
                continue;
            }

            CollectionUnit expected = plan.Effects[i].Unit;
            bool descriptorsAbsent = graph.Units[i].Descriptors is null;
            ImmutableArray<ResourceIdentity> descriptors = descriptorsAbsent ? [] : expected.Descriptors;
            if (!eligible.TryGetValue(expected.Blob, out CollectionEffect? current) ||
                current.Unit.ByteLength != expected.ByteLength ||
                !current.Unit.Descriptors.SequenceEqual(descriptors))
            {
                return "A remaining reviewed unit is no longer eligible.";
            }
        }

        return null;
    }

    private static async Task<CollectionExecutionRecord> RunExecutionAsync(WorkspaceCatalog catalog,
        CollectionExecutionRecord execution,
        GraphInspectionScope scope, CollectionExecutionFence fence, CollectionNativeProgress native,
        DateTimeOffset validationTime, CancellationToken ct)
    {
        Dictionary<StorageDomainId, WorkspaceStorageDomain> domains = scope.Bindings
            .Select(static binding => binding.Domain)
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
                    await DocumentStore.PruneCollectionUnitAsync(domain, effect.Unit,
                        native == CollectionNativeProgress.DescriptorsAbsent,
                        catalog.HitCollectionExecutionAsync);
                    execution = await UpdateAsync(CollectionUnitProgress.DescriptorsPruned, position,
                        "descriptor-progress");
                }

                await DocumentStore.ReclaimCollectionBlobAsync(domain, effect.Unit,
                    native == CollectionNativeProgress.BlobAbsent,
                    catalog.HitCollectionExecutionAsync);
                native = CollectionNativeProgress.Intact;
                execution = await UpdateAsync(CollectionUnitProgress.Pending, position + 1, "unit-receipt");
            }

            fence.Clear();
            return await catalog.UpdateCollectionExecutionAsync(execution, new(plan.Effects.Length,
                CollectionUnitProgress.Pending,
                CollectionExecutionState.Completed), "terminal-receipt", CancellationToken.None);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await catalog.UpdateCollectionExecutionAsync(execution,
                execution.Progress with { State = CollectionExecutionState.Cancelled },
                "cancellation", CancellationToken.None);
        }

        Task<CollectionExecutionRecord> UpdateAsync(CollectionUnitProgress phase, int position, string boundary) =>
            catalog.UpdateCollectionExecutionAsync(execution, new(position, phase, CollectionExecutionState.Executing),
                boundary, CancellationToken.None);
    }

    private static CollectionExecutionOutcome ExecutionResult(CollectionExecutionReceipt receipt,
        bool requireCompletion = false) =>
        new(!requireCompletion || !receipt.RecoveryRequired, receipt, null, null);

    private static CollectionExecutionOutcome ReconciliationResult(CollectionExecutionRecord execution, bool canResume,
        string? detail) =>
        new(canResume, null, null, new(execution.Receipt, canResume, detail));

    private static CollectionExecutionOutcome ValidationResult(string sha, CollectionValidationState state,
        GraphObservationGeneration? generation = null, DateTimeOffset? evaluatedUtc = null) =>
        new(state == CollectionValidationState.Valid, null, new(1, sha, state, generation, evaluatedUtc), null);
}

internal enum CollectionNativeProgress
{
    Intact,
    DescriptorsAbsent,
    BlobAbsent
}

public sealed record CollectionExecutionReconciliation(
    CollectionExecutionReceipt Execution,
    bool CanResume,
    string? Detail);

public sealed record CollectionExecutionOutcome(
    bool Success,
    CollectionExecutionReceipt? Receipt,
    CollectionValidation? Validation,
    CollectionExecutionReconciliation? Reconciliation);