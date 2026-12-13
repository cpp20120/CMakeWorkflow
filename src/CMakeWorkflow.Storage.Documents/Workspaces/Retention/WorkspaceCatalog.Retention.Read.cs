using System.Collections.Immutable;
using System.Security.Cryptography;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public sealed partial class WorkspaceCatalog
{
    public WorkspaceRetentionSnapshot InspectRetention(WorkspaceId workspace, CancellationToken ct = default) =>
        ReadRetentionAuthority([workspace], 250_000, 256L * 1024 * 1024, ct) ??
        throw new InvalidOperationException(
            "Run 'workspace retention migrate --offline' to enable the Workspace retention authority.");

    public RetentionObligation InspectRetentionPin(WorkspaceId workspace, RetentionPinId id) =>
        InspectHold(workspace, id.Value, 1);

    public RetentionObligation InspectRetentionLease(WorkspaceId workspace, RetentionLeaseId id) =>
        InspectHold(workspace, id.Value, 2);

    private RetentionObligation InspectHold(WorkspaceId workspace, Guid id, int kind)
    {
        using SqliteConnection connection = Open(readOnly: true);
        RequireRetentionSchema(connection);
        using SqliteTransaction tx = BeginRead(connection);
        (RetentionCommandRow origin, RetentionCommandRow head) = ReadHold(connection, tx, workspace, id, kind) ??
                                                                 throw new KeyNotFoundException(
                                                                     "Retention hold is absent.");
        WorkspaceStorageDomain domain =
            FindBoundRetentionDomain(connection, tx, workspace, origin.Intent.Subject!.Resource.Domain);
        return ProjectHold(origin, head, domain);
    }

    internal WorkspaceRetentionSnapshot? ReadRetentionAuthority(ImmutableArray<WorkspaceId> workspaces, int limit,
        long maximumBytes,
        CancellationToken ct)
    {
        using SqliteConnection connection = Open(readOnly: true);
        using SqliteTransaction tx = BeginRead(connection);
        if (!HasRetentionSchema(connection, tx))
        {
            return null;
        }

        Guid catalog = ReadCatalogIdentity(connection, tx);
        ImmutableArray<RetentionPolicyVersion>.Builder
            policies = ImmutableArray.CreateBuilder<RetentionPolicyVersion>();
        ImmutableArray<RetentionObligation>.Builder pins = ImmutableArray.CreateBuilder<RetentionObligation>();
        ImmutableArray<RetentionObligation>.Builder leases = ImmutableArray.CreateBuilder<RetentionObligation>();
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        hash.AppendData("cmwf-retention-authority-v1"u8);
        foreach (WorkspaceId workspace in workspaces.OrderBy(static value => value.Value))
        {
            ct.ThrowIfCancellationRequested();
            _ = ReadWorkspace(connection, tx, workspace);
            hash.AppendData(workspace.Value.ToByteArray(bigEndian: true));
            using (SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = """
                       SELECT p.policy,p.revision,c.operation,c.workspace,c.intent,c.intent_sha,c.receipt,c.receipt_sha,c.complete,
                              a.revision,h.operation,h.workspace,h.intent,h.intent_sha,h.receipt,h.receipt_sha,h.complete
                       FROM retention_policies p JOIN retention_commands c ON p.operation=c.operation
                       LEFT JOIN retention_activations a ON a.workspace=p.workspace AND a.policy=p.policy
                       LEFT JOIN retention_commands h ON h.operation=a.operation
                       WHERE p.workspace=$workspace ORDER BY p.policy,p.revision;
                       """, ("$workspace", WorkspaceIdentity.Encode(workspace.Value))))
            using (SqliteDataReader row = command.ExecuteReader())
            {
                while (row.Read())
                {
                    RequireRoom();
                    Guid id = WorkspaceIdentity.Parse(row.GetString(0));
                    long revision = row.GetInt64(1);
                    RetentionCommandRow published = ReadRetentionCommand(row, 2, Consume);
                    long active = row.IsDBNull(9) ? 0 : row.GetInt64(9);
                    RetentionCommandRow? activation = active > 0 ? ReadRetentionCommand(row, 10, Consume) : null;
                    if (published.Intent.Catalog != catalog || published.Intent.Scope.Workspace != workspace ||
                        published.Intent.Id != id ||
                        published.Intent.Kind != RetentionMutationKind.PublishPolicy ||
                        published.Data.Revision != revision ||
                        (activation is { } activated &&
                         (activated.Intent.Catalog != catalog || activated.Intent.Scope.Workspace != workspace ||
                          activated.Intent.Id != id || activated.Intent.Kind != RetentionMutationKind.ActivatePolicy ||
                          activated.Data.Revision != active)))
                    {
                        throw new InvalidDataException("Retention policy index differs from its canonical evidence.");
                    }

                    policies.Add(new(workspace, new(id), new(revision), new(active), published.Intent.Rules,
                        published.Intent.Reason!, published.Receipt,
                        active == revision ? activation?.Receipt : null));
                    AddEvidence(1, published);
                    if (activation is not null)
                    {
                        AddEvidence(2, activation);
                    }
                }
            }

            Dictionary<StorageDomainId, WorkspaceStorageDomain> domains = ReadBindings(connection, tx, workspace)
                .ToDictionary(static binding => binding.Domain.Id, static binding => binding.Domain);
            using SqliteCommand holds = Command(connection, tx, static sql => sql.CommandText = """
                SELECT o.operation,o.workspace,o.intent,o.intent_sha,o.receipt,o.receipt_sha,o.complete,
                       h.operation,h.workspace,h.intent,h.intent_sha,h.receipt,h.receipt_sha,h.complete,r.kind,r.id
                FROM retention_holds r JOIN retention_commands o ON o.operation=r.origin JOIN retention_commands h ON h.operation=r.head
                WHERE r.workspace=$workspace ORDER BY r.kind,r.id;
                """, ("$workspace", WorkspaceIdentity.Encode(workspace.Value)));
            using SqliteDataReader hold = holds.ExecuteReader();
            while (hold.Read())
            {
                RequireRoom();
                int kind = hold.GetInt32(14);
                (RetentionCommandRow origin, RetentionCommandRow head) =
                    ReadHoldRows(hold, workspace, kind, WorkspaceIdentity.Parse(hold.GetString(15)), Consume);
                if (origin.Intent.Catalog != catalog || head.Intent.Catalog != catalog ||
                    !domains.TryGetValue(origin.Intent.Subject!.Resource.Domain, out WorkspaceStorageDomain? domain))
                {
                    throw new InvalidDataException("The retention hold's catalog or storage scope cannot be verified.");
                }

                (kind == 1 ? pins : leases).Add(ProjectHold(origin, head, domain));
                AddEvidence(3, origin);
                AddEvidence(4, head);
            }

            hash.AppendData([0]);
        }

        WorkspaceRetentionSnapshot snapshot = new(catalog, policies.ToImmutable(), pins.ToImmutable(),
            leases.ToImmutable(),
            Convert.ToHexStringLower(hash.GetHashAndReset()), "");
        return snapshot with { Sha256 = RetentionPolicyEvaluator.InventoryDigest(snapshot, ct) };

        void RequireRoom()
        {
            ct.ThrowIfCancellationRequested();
            if (policies.Count + pins.Count + leases.Count >= limit)
            {
                throw new GraphLimitException("Workspace retention inventory budget reached.");
            }
        }

        void Consume(long count)
        {
            if (count > maximumBytes - bytes)
            {
                throw new GraphLimitException("Workspace retention evidence read budget reached.");
            }

            bytes += count;
        }

        void AddEvidence(byte tag, RetentionCommandRow row)
        {
            Span<byte> value = stackalloc byte[65];
            value[0] = tag;
            _ = Convert.FromHexString(row.IntentSha).AsSpan().TryCopyTo(value[1..33]);
            _ = Convert.FromHexString(row.ReceiptSha).AsSpan().TryCopyTo(value[33..]);
            hash.AppendData(value);
        }
    }

    private static RetentionObligation ProjectHold(RetentionCommandRow origin, RetentionCommandRow head,
        WorkspaceStorageDomain domain)
    {
        bool pin = origin.Intent.Kind == RetentionMutationKind.AddPin;
        RetentionSubject subject = origin.Intent.Subject!;
        return new(origin.Intent.Scope.Workspace, pin ? new(origin.Intent.Id) : null,
            pin ? null : new(origin.Intent.Id), origin.Intent.Owner!.Value,
            subject, origin.Intent.Reason!, head.Data.Revision, head.Data.State, head.Data.Created, head.Data.Observed,
            head.Data.Expires,
            origin.Intent.Operation, head.Receipt,
            WorkspaceHoldVersion(domain, subject.Resource) is not null ? NativeHoldName(origin.Intent) : null);
    }

    internal static void ProjectRetentionRoots(WorkspaceRetentionSnapshot snapshot, StorageDomainId catalog,
        ResourceGraphWriter writer)
    {
        foreach (RetentionPolicyVersion policy in snapshot.Policies)
        {
            if (policy.ActiveRevision != policy.Revision || !policy.Rules.Any(static rule => rule.Mode is
                    RetentionMode.Indefinite or RetentionMode.Duration or RetentionMode.ActiveAndRecoverable))
            {
                continue;
            }

            ResourceIdentity evidence = new(catalog, ResourceKind.WorkspaceRetentionDeclaration,
                policy.Publication.Evidence.Sha256);
            writer.AddResource(evidence);
            writer.AddReference(GraphReferences.Observe(
                new(catalog, ResourceKind.Workspace, WorkspaceIdentity.Encode(policy.Workspace.Value)),
                evidence, "workspace-retention-declaration", TargetExistence.Required));
            GraphReferences.Root(writer, evidence, RetentionRootKind.WorkspacePolicy, RetentionProtection.Unresolved,
                "Active Workspace rules require policy evaluation and native enforcement evidence", "active",
                policy.Workspace);
        }

        foreach (RetentionObligation hold in snapshot.Pins.Concat(snapshot.Leases))
        {
            if (hold.State == RetentionObligationState.Released)
            {
                continue;
            }

            bool pin = hold.Pin is not null;
            ResourceIdentity evidence = new(catalog, ResourceKind.WorkspaceRetentionDeclaration,
                hold.Mutation.Evidence.Sha256);
            writer.AddResource(evidence);
            writer.AddReference(GraphReferences.Observe(
                new(catalog, ResourceKind.Workspace, WorkspaceIdentity.Encode(hold.Workspace.Value)),
                evidence, "workspace-retention-declaration", TargetExistence.Required));
            ResourceIdentity target = hold.Subject.Resource;
            RetentionRootKind kind = pin ? RetentionRootKind.WorkspacePin : RetentionRootKind.WorkspaceLease;
            RetentionRoot root = new(ResourceTarget.From(target), evidence, writer.Authority, kind,
                RetentionProtection.Unresolved,
                hold.Reason, hold.State.ToString(), hold.Workspace);
            if (hold.State == RetentionObligationState.Effective && hold.NativeHoldName is { } name)
            {
                root = root with
                {
                    Protection = RetentionProtection.Authoritative,
                    NativeHold = new(target.Domain, ResourceKind.DocumentRetention, "2/" + name)
                };
            }

            writer.DeclareRoot(root);
        }

        writer.CompleteKind(ResourceKind.WorkspaceRetentionDeclaration);
        writer.DescribeReferenceFamily("workspace-retention-declaration");
    }
}