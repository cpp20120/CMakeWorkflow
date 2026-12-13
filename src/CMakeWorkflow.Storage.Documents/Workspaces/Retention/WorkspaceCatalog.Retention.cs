using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public sealed partial class WorkspaceCatalog
{
    public byte[] PlanRetentionPolicy(RetentionPolicyChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return WorkspaceRetentionWire.Encode(new(CatalogIdentity(), change.Scope, change.Operation,
            RetentionMutationKind.PublishPolicy,
            change.Policy.Value, change.ExpectedRevision.Value, Reason: change.Reason, Rules: change.Rules));
    }

    public Task<RetentionMutationReceipt> ApplyRetentionPolicyAsync(ReadOnlyMemory<byte> plan, string expectedSha256,
        CancellationToken ct = default)
    {
        string digest = WorkspaceIdentity.RequireDigest(expectedSha256);
        RetentionIntent intent = WorkspaceRetentionWire.ReadIntent(plan.Span);
        return WorkspaceIdentity.Digest(plan.Span) == digest && intent.Kind == RetentionMutationKind.PublishPolicy
            ? MutateRetentionAsync(intent, TimeProvider.System, ct)
            : throw new InvalidDataException("The approved retention policy plan does not match.");
    }

    public Task<RetentionMutationReceipt> ActivateRetentionPolicyAsync(RetentionPolicyActivation activation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(activation);
        return MutateRetentionAsync(new(Guid.Empty, activation.Scope, activation.Operation,
                RetentionMutationKind.ActivatePolicy,
                activation.Policy.Value, activation.Revision.Value, activation.ExpectedActiveRevision.Value),
            TimeProvider.System, ct);
    }

    public Task<RetentionMutationReceipt> AddRetentionPinAsync(RetentionPinRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MutateRetentionAsync(new(Guid.Empty, request.Scope, request.Operation, RetentionMutationKind.AddPin,
                request.Pin.Value, 0, Owner: request.Owner, Subject: request.Subject, Reason: request.Reason),
            TimeProvider.System, ct);
    }

    public Task<RetentionMutationReceipt> ReleaseRetentionPinAsync(RetentionPinId pin, RetentionHoldChange change,
        CancellationToken ct = default) =>
        ChangeHoldAsync(RetentionMutationKind.ReleasePin, pin.Value, change, null, TimeProvider.System, ct);

    public Task<RetentionMutationReceipt> AcquireRetentionLeaseAsync(RetentionLeaseRequest request,
        TimeProvider? clock = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MutateRetentionAsync(new(Guid.Empty, request.Scope, request.Operation,
                RetentionMutationKind.AcquireLease,
                request.Lease.Value, 0, Owner: request.Owner, Subject: request.Subject, Reason: request.Reason,
                Duration: request.Duration),
            clock ?? TimeProvider.System, ct);
    }

    public Task<RetentionMutationReceipt> RenewRetentionLeaseAsync(RetentionLeaseId lease, RetentionHoldChange change,
        TimeSpan duration, TimeProvider? clock = null, CancellationToken ct = default) =>
        ChangeHoldAsync(RetentionMutationKind.RenewLease, lease.Value, change, duration, clock ?? TimeProvider.System,
            ct);

    public Task<RetentionMutationReceipt> ReleaseRetentionLeaseAsync(RetentionLeaseId lease, RetentionHoldChange change,
        TimeProvider? clock = null, CancellationToken ct = default) =>
        ChangeHoldAsync(RetentionMutationKind.ReleaseLease, lease.Value, change, null, clock ?? TimeProvider.System,
            ct);

    private Task<RetentionMutationReceipt> ChangeHoldAsync(RetentionMutationKind kind, Guid id,
        RetentionHoldChange change,
        TimeSpan? duration, TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        return MutateRetentionAsync(new(Guid.Empty, change.Scope, change.Operation, kind,
            id, change.ExpectedRevision, Owner: change.Owner, Duration: duration), clock, ct);
    }

    public RetentionMutationReceipt InspectRetentionMutation(WorkspaceId workspace, RetentionMutationId operation)
    {
        using SqliteConnection connection = Open(readOnly: true);
        RequireRetentionSchema(connection);
        return RequireRetentionCommand(connection, workspace, operation).Receipt;
    }

    public async Task<RetentionMutationReceipt> ReconcileRetentionAsync(WorkspaceId workspace,
        RetentionMutationId operation,
        CancellationToken ct = default)
    {
        RetentionCommandRow row;
        WorkspaceStorageDomain domain;
        RetentionCommandRow origin;
        using (FileStream recovery = OpenRetentionAuthorityLease())
        using (SqliteConnection connection = Open(readOnly: false))
        {
            RequireRetentionSchema(connection);
            row = RequireRetentionCommand(connection, workspace, operation);
            if (row.Complete)
            {
                return row.Receipt;
            }

            origin = RequireRetentionCommand(connection, workspace, row.Data.Acquisition);
            domain = FindBoundRetentionDomain(connection, null, workspace, origin.Intent.Subject!.Resource.Domain);
        }

        int? version = WorkspaceHoldVersion(domain, origin.Intent.Subject!.Resource);
        bool release = row.Intent.Kind is RetentionMutationKind.ReleasePin or RetentionMutationKind.ReleaseLease;
        using DocumentStore.WorkspaceHoldStore? native = version is { } schema
            ? await DocumentStore.OpenWorkspaceHoldAsync(domain.Location, schema, ct).ConfigureAwait(false)
            : null;
        using FileStream lease = OpenRetentionAuthorityLease();
        using SqliteConnection authority = Open(readOnly: false);
        row = RequireRetentionCommand(authority, workspace, operation);
        if (row.Complete)
        {
            return row.Receipt;
        }

        (RetentionCommandRow _, RetentionCommandRow head) =
            ReadHold(authority, null, workspace, row.Intent.Id, HoldKind(row.Intent.Kind)) ??
            throw new InvalidDataException("Pending retention mutation has no hold.");
        if (head.Intent.Operation != operation ||
            FindBoundRetentionDomain(authority, null, workspace, domain.Id) != domain)
        {
            throw new InvalidOperationException("The hold or native placement changed before reconciliation.");
        }

        RetentionReceiptData result = row.Data;
        bool complete = true;
        await HitAsync("retention-before-enforcement", ct).ConfigureAwait(false);
        if (native is null && !release)
        {
            result = result with
            {
                State = RetentionObligationState.Unresolved,
                Detail = "No native enforcement adapter covers this target."
            };
            complete = false;
        }
        else if (native is not null)
        {
            string name = NativeHoldName(origin.Intent);
            DocumentId target = new(origin.Intent.Subject.Resource.NativeId);
            if (release)
            {
                native.Release(name, target, ct);
            }
            else
            {
                try
                {
                    await native.EnsureAsync(name, target, ct).ConfigureAwait(false);
                }
                catch (KeyNotFoundException)
                {
                    result = result with
                    {
                        State = RetentionObligationState.Unresolved,
                        Detail = "The native target is absent."
                    };
                    complete = false;
                }
            }
        }

        await HitAsync("retention-after-enforcement", ct).ConfigureAwait(false);
        if (complete)
        {
            result = release
                ? result with
                {
                    State = RetentionObligationState.Released,
                    Detail = "This authority's hold was released."
                }
                : result with
                {
                    State = RetentionObligationState.Effective,
                    Detail = "The exact native document pin was verified."
                };
        }

        await HitAsync("retention-before-finalization", ct).ConfigureAwait(false);
        using SqliteTransaction tx = (SqliteTransaction)await authority.BeginTransactionAsync(ct).ConfigureAwait(false);
        RetentionCommandRow finished = FinishRetentionCommand(authority, tx, row, result, complete);
        await HitAsync("retention-after-receipt", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await HitAsync("retention-after-finalization", ct).ConfigureAwait(false);
        return finished.Receipt;
    }

    private async Task<RetentionMutationReceipt> MutateRetentionAsync(RetentionIntent intent, TimeProvider clock,
        CancellationToken ct)
    {
        RetentionCommandRow row;
        using (FileStream lease = OpenRetentionAuthorityLease())
        using (SqliteConnection connection = Open(readOnly: false))
        {
            RequireRetentionSchema(connection);
            Guid catalog = ReadCatalogIdentity(connection, null);
            if (intent.Catalog != Guid.Empty && intent.Catalog != catalog)
            {
                throw new InvalidOperationException("Retention intent belongs to a different Workspace catalog.");
            }

            intent = intent with { Catalog = catalog };
            byte[] frame = WorkspaceRetentionWire.Encode(intent);
            RetentionCommandRow? prior = FindRetentionCommand(connection, null, intent.Operation);
            if (prior is not null)
            {
                row = prior.IntentSha == WorkspaceIdentity.Digest(frame)
                    ? prior
                    : throw new InvalidOperationException(
                        "Retention mutation identity already has a different intent.");
            }
            else
            {
                await HitAsync("retention-before-intent", ct).ConfigureAwait(false);
                using SqliteTransaction tx =
                    (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
                RequireActiveLifecycle(connection, tx, intent.Scope.Workspace);
                WorkspaceDescriptor descriptor = ReadWorkspace(connection, tx, intent.Scope.Workspace);
                if (descriptor.Revision != intent.Scope.ExpectedRevision)
                {
                    throw new InvalidOperationException("Workspace retention intent has a stale Workspace revision.");
                }

                bool policy =
                    intent.Kind is RetentionMutationKind.PublishPolicy or RetentionMutationKind.ActivatePolicy;
                DateTimeOffset submitted = clock.GetUtcNow();
                RetentionReceiptData receipt = policy
                    ? PreparePolicy(connection, tx, intent, submitted)
                    : PrepareHold(connection, tx, intent, submitted);
                row = InsertRetentionCommand(connection, tx, intent, frame, receipt, complete: policy);
                if (policy)
                {
                    WritePolicyHead(connection, tx, row);
                }
                else
                {
                    WriteHoldHead(connection, tx, row);
                }

                await HitAsync("retention-before-authority-commit", ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                await HitAsync("retention-after-intent", ct).ConfigureAwait(false);
            }
        }

        return row.Complete
            ? row.Receipt
            : await ReconcileRetentionAsync(intent.Scope.Workspace, intent.Operation, ct).ConfigureAwait(false);
    }

    private static RetentionReceiptData PreparePolicy(SqliteConnection connection, SqliteTransaction tx,
        RetentionIntent intent, DateTimeOffset now)
    {
        (long latest, long active) = ReadPolicyHead(connection, tx, intent.Scope.Workspace, intent.Id);
        if (intent.ExpectedRevision != latest ||
            (intent.Kind == RetentionMutationKind.ActivatePolicy &&
             (intent.ExpectedActive != active || latest == active)))
        {
            throw new InvalidOperationException("Retention policy revision or activation precondition is stale.");
        }

        if (intent.Kind == RetentionMutationKind.ActivatePolicy)
        {
            return new(RetentionObligationState.Activated, latest, latest, intent.Operation, now, now, null,
                "Policy revision activated.");
        }

        foreach (RetentionRule rule in intent.Rules)
        {
            if (rule.Target is { } target)
            {
                _ = FindBoundRetentionDomain(connection, tx, intent.Scope.Workspace, target.Domain);
                if (!RetentionPolicyEvaluator.MatchesKind(rule.Family, target.Kind))
                {
                    throw new InvalidDataException(
                        "A resource-specific rule does not match the target's native resource kind.");
                }
            }
        }

        return new(RetentionObligationState.Published, checked(latest + 1), active, intent.Operation, now, now, null,
            "Immutable policy revision published.");
    }

    private static RetentionReceiptData PrepareHold(SqliteConnection connection, SqliteTransaction tx,
        RetentionIntent intent, DateTimeOffset now)
    {
        (RetentionCommandRow Origin, RetentionCommandRow Head)? current = ReadHold(connection, tx,
            intent.Scope.Workspace, intent.Id, HoldKind(intent.Kind));
        if (intent.Kind is RetentionMutationKind.AddPin or RetentionMutationKind.AcquireLease)
        {
            if (current is not null)
            {
                throw new InvalidOperationException("Retention hold identity already exists.");
            }

            _ = FindBoundRetentionDomain(connection, tx, intent.Scope.Workspace, intent.Subject!.Resource.Domain);
            return new(RetentionObligationState.EnforcementPending, 1, 0, intent.Operation, now, now,
                intent.Duration is { } initial ? now + initial : null, "Native enforcement has not yet been verified.");
        }

        (RetentionCommandRow origin, RetentionCommandRow head) =
            current ?? throw new KeyNotFoundException("Retention hold is absent.");
        if (origin.Intent.Owner != intent.Owner || head.Data.Revision != intent.ExpectedRevision ||
            head.Data.State is not (RetentionObligationState.Effective or RetentionObligationState.Unresolved))
        {
            throw new InvalidOperationException("The retention holder, revision, or lifecycle state does not match.");
        }

        bool renewal = intent.Kind == RetentionMutationKind.RenewLease;
        if (renewal && now < head.Data.Observed)
        {
            throw new InvalidOperationException("Lease renewal clock precedes the last recorded lease event.");
        }

        DateTimeOffset recorded = now >= head.Data.Observed ? now : head.Data.Observed;
        return new(renewal ? RetentionObligationState.EnforcementPending : RetentionObligationState.ReleaseRequested,
            checked(head.Data.Revision + 1), 0, origin.Intent.Operation, head.Data.Created, recorded,
            intent.Duration is { } interval ? now + interval : head.Data.Expires,
            renewal
                ? "Lease renewal awaits native verification."
                : "This authority's release is pending native verification.");
    }

    private static RetentionCommandRow RequireRetentionCommand(SqliteConnection connection, WorkspaceId workspace,
        RetentionMutationId operation)
    {
        RetentionCommandRow row = FindRetentionCommand(connection, null, operation) ??
                                  throw new KeyNotFoundException("Retention mutation is absent.");
        return row.Intent.Scope.Workspace == workspace && row.Intent.Catalog == ReadCatalogIdentity(connection, null)
            ? row
            : throw new InvalidDataException("Retention mutation has a different Workspace or catalog scope.");
    }

    private static int HoldKind(RetentionMutationKind kind) => kind switch
    {
        RetentionMutationKind.AddPin or RetentionMutationKind.ReleasePin => 1,
        RetentionMutationKind.AcquireLease or RetentionMutationKind.RenewLease
            or RetentionMutationKind.ReleaseLease => 2,
        RetentionMutationKind.None or RetentionMutationKind.PublishPolicy or RetentionMutationKind.ActivatePolicy =>
            throw new InvalidDataException("This mutation does not identify a retention hold."),
        _ => throw new InvalidDataException("This mutation does not identify a retention hold.")
    };

    private static int? WorkspaceHoldVersion(WorkspaceStorageDomain domain, ResourceIdentity target)
    {
        int? version = (domain.Kind, domain.Schema) switch
        {
            (WorkspaceStorageKind.DocumentStore, "document-catalog-2") => 2,
            (WorkspaceStorageKind.DocumentStore, "document-catalog-3") => 3,
            (WorkspaceStorageKind.DocumentStore, "document-catalog-4") => 4,
            (WorkspaceStorageKind.DocumentStore, "document-catalog-5") => 5,
            (WorkspaceStorageKind.Campaign, "document-catalog-6") => 6,
            (WorkspaceStorageKind.Campaign, "document-catalog-7") => 7,
            (WorkspaceStorageKind.Campaign, "document-catalog-8") => 8,
            (WorkspaceStorageKind.Campaign, "document-catalog-9") => 9,
            _ => null
        };
        return target.Kind == ResourceKind.Document && target.NativeId.Length == 64 &&
               target.NativeId.All(char.IsAsciiHexDigitLower)
            ? version
            : null;
    }

    private static string NativeHoldName(RetentionIntent origin) =>
        DocumentStore.WorkspaceHoldPrefix + WorkspaceIdentity.Encode(origin.Catalog) + "/" +
        WorkspaceIdentity.Encode(origin.Scope.Workspace.Value) + "/" +
        (HoldKind(origin.Kind) == 1 ? "pin/" : "lease/") + WorkspaceIdentity.Encode(origin.Id);
}