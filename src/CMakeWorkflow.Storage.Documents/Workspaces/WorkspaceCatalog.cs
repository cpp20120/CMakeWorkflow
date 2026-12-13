using System.Collections.Immutable;
using System.Text;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

/// <summary>Local placement and administrative authority. Domain writers retain their own storage contracts.</summary>
public sealed partial class WorkspaceCatalog
{
    private readonly string database;
    private readonly string evidence;
    private readonly Func<string, CancellationToken, Task>? fault;

    public WorkspaceCatalog(string directory) : this(directory, null)
    {
    }

    internal WorkspaceCatalog(string directory, Func<string, CancellationToken, Task>? fault)
    {
        DirectoryPath = WorkspaceStorageProbe.Canonical(directory);
        database = Path.Combine(DirectoryPath, "workspace.sqlite");
        evidence = Path.Combine(DirectoryPath, "evidence");
        this.fault = fault;
    }

    public string DirectoryPath { get; }

    public Task<WorkspaceMutationResult> CreateAsync(Guid operation, TenantId tenant, PrincipalId owner, string name,
        CancellationToken ct = default)
    {
        byte[] seed = Encoding.ASCII.GetBytes("cmwf-workspace-id-v1/" + WorkspaceIdentity.Encode(operation));
        byte[] hash = System.Security.Cryptography.SHA256.HashData(seed);
        hash[6] = (byte)((hash[6] & 15) | 128);
        hash[8] = (byte)((hash[8] & 63) | 128);
        WorkspaceDescriptor descriptor =
            new(new(new Guid(hash.AsSpan(0, 16), bigEndian: true)), tenant, owner, name, new(1));
        string intent = WorkspaceIdentity.Digest(WorkspaceWire.Encode(descriptor));
        return MutateAsync(operation, intent, WorkspaceMutationKind.Create, descriptor, null,
            static (_, _) => { }, ct);
    }

    public ImmutableArray<WorkspaceDescriptor> List()
    {
        if (!File.Exists(WorkspaceStorageProbe.Canonical(database)))
        {
            return [];
        }

        using SqliteConnection connection = Open(readOnly: true);
        using SqliteCommand command = Command(connection, null,
            static sql => sql.CommandText = DescriptorQuery + " ORDER BY id;");
        using SqliteDataReader reader = command.ExecuteReader();
        ImmutableArray<WorkspaceDescriptor>.Builder rows = ImmutableArray.CreateBuilder<WorkspaceDescriptor>();
        while (reader.Read())
        {
            rows.Add(ReadDescriptor(reader));
        }

        return rows.ToImmutable();
    }

    public WorkspaceDescriptor Inspect(WorkspaceId workspace)
    {
        using SqliteConnection connection = Open(readOnly: true);
        return ReadWorkspace(connection, null, workspace);
    }

    public ImmutableArray<WorkspaceStorageBinding> ListStorage(WorkspaceId workspace)
    {
        using SqliteConnection connection = Open(readOnly: true);
        _ = ReadWorkspace(connection, null, workspace);
        return ReadBindings(connection, null, workspace);
    }

    /// <summary>Registers a recognized existing domain after checking its physical layout and the expected revision.</summary>
    public async Task<WorkspaceMutationResult> RegisterAsync(Guid operation, WorkspaceId workspace,
        WorkspaceRevision expected,
        StorageBindingId binding, WorkspaceStorageDomain domain, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domain);
        if (domain.Kind == WorkspaceStorageKind.ExecutionLedger)
        {
            throw new InvalidOperationException("Execution ledger registration requires offline adoption.");
        }

        domain = domain with { Location = WorkspaceStorageProbe.Normalize(domain.Location) };
        ValidateContract(domain);
        string intent = HashParts(WorkspaceIdentity.Encode(workspace.Value), WorkspaceIdentity.Revision(expected.Value)
                .ToString(System.Globalization.CultureInfo.InvariantCulture), WorkspaceIdentity.Encode(binding.Value),
            WorkspaceIdentity.Encode(domain.Id.Value), domain.Kind.ToString(), domain.Location, domain.Schema,
            domain.Capabilities.ToString(), WorkspaceIdentity.Encode(domain.Tenant.Value),
            WorkspaceIdentity.Encode(domain.Authority.Value),
            domain.Mode.ToString(), domain.ShareContract ?? "");
        if (await FindMutationAsync(operation, intent, WorkspaceMutationKind.Register, ct).ConfigureAwait(false) is
            { } replay)
        {
            return replay;
        }

        _ = WorkspaceStorageProbe.Canonical(domain.Location);
        if (!Path.Exists(domain.Location))
        {
            throw new InvalidDataException("Storage root does not exist: " + domain.Location);
        }

        using FileStream lease =
            Core.Persistence.DeploymentStorageLease.Open(domain.Location, exclusive: true);
        WorkspaceStorageProbe.Require(domain);
        WorkspaceDescriptor current = Inspect(workspace);
        return await MutateAsync(operation, intent, WorkspaceMutationKind.Register, Next(current, expected), null,
            (connection, tx) =>
            {
                WorkspaceStorageProbe.Require(domain);
                AddBinding(connection, tx, current, binding, domain);
            }, ct).ConfigureAwait(false);
    }

    internal async Task<WorkspaceMutationResult> CommitAdoptionAsync(WorkspaceAdoptionPlan plan, byte[] frame,
        CancellationToken ct)
    {
        string intent = WorkspaceIdentity.Digest(frame);
        if (await FindMutationAsync(plan.Operation, intent, WorkspaceMutationKind.Adopt, ct).ConfigureAwait(false) is
            { } replay)
        {
            return replay;
        }

        WorkspaceDescriptor current = Inspect(plan.Workspace);
        return await MutateAsync(plan.Operation, intent, WorkspaceMutationKind.Adopt,
            Next(current, plan.ExpectedRevision), frame,
            (connection, tx) =>
            {
                if (WorkspaceStorageProbe.Overlaps(DirectoryPath, plan.Deployment))
                {
                    throw new InvalidDataException("Workspace catalog overlaps the deployment.");
                }

                if (ReadCatalogIdentity(connection, tx) != plan.Catalog)
                {
                    throw new InvalidOperationException("Adoption plan belongs to a different Workspace catalog.");
                }

                RequireDeploymentPlacement(connection, tx, plan);
                using SqliteCommand insert = Command(connection, tx,
                    static sql =>
                        sql.CommandText =
                            "INSERT INTO deployments(workspace,location,legacy_id,operation) VALUES($workspace,$location,$legacy,$operation) ON CONFLICT DO NOTHING;",
                    ("$workspace", WorkspaceIdentity.Encode(plan.Workspace.Value)), ("$location", plan.Deployment),
                    ("$legacy", plan.LegacyId), ("$operation", WorkspaceIdentity.Encode(plan.Operation)));
                if (insert.ExecuteNonQuery() != 1)
                {
                    throw new InvalidOperationException(
                        "The Workspace, placement, or execution identity already has an adoption.");
                }

                foreach (AdoptionBinding binding in plan.Bindings)
                {
                    WorkspaceStorageDomain domain = new(binding.Domain, binding.Kind, binding.Location, binding.Schema,
                        binding.Capabilities, current.Tenant, current.Owner, WorkspaceStorageMode.Dedicated, null);
                    AddBinding(connection, tx, current, binding.Id, domain);
                }
            }, ct).ConfigureAwait(false);
    }

    internal async Task<WorkspaceMutationResult?> FindMutationAsync(Guid operation, string intent,
        WorkspaceMutationKind kind, CancellationToken ct)
    {
        string key = WorkspaceIdentity.Encode(operation);
        if (!File.Exists(WorkspaceStorageProbe.Canonical(database)))
        {
            return null;
        }

        using SqliteConnection connection = Open(readOnly: !File.Exists(database + "-journal"));
        return await ReadResultAsync(FindReceipt(connection, null, key), intent, kind, ct).ConfigureAwait(false);
    }

    /// <summary>Reconciles SQLite authority, immutable evidence, and the current storage schemas.</summary>
    public async Task VerifyAsync(WorkspaceId workspace, CancellationToken ct = default)
    {
        using SqliteConnection connection = Open(readOnly: true);
        using SqliteTransaction tx = BeginRead(connection);
        using SqliteCommand integrity =
            Command(connection, tx, static sql => sql.CommandText = "PRAGMA integrity_check;");
        using SqliteCommand foreignKeys =
            Command(connection, tx, static sql => sql.CommandText = "PRAGMA foreign_key_check;");
        if (await integrity.ExecuteScalarAsync(ct).ConfigureAwait(false) is not "ok" ||
            await foreignKeys.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
        {
            throw new InvalidDataException("Workspace catalog failed SQLite integrity checks.");
        }

        WorkspaceDescriptor expected = ReadWorkspace(connection, tx, workspace);
        ImmutableArray<WorkspaceStorageBinding> bindings = ReadBindings(connection, tx, workspace);
        ImmutableArray<long> lifecycle = ReadLifecycleRevisions(connection, tx, workspace);
        int transition = 0;
        using SqliteCommand command = Command(connection, tx,
            static sql => sql.CommandText = ReceiptQuery + " WHERE workspace=$workspace ORDER BY revision;",
            ("$workspace", WorkspaceIdentity.Encode(workspace.Value)));
        using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        long revision = 0;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            while (transition < lifecycle.Length && lifecycle[transition] == revision + 1)
            {
                revision++;
                transition++;
            }

            ReceiptRow row = ReadReceipt(reader);
            WorkspaceMutationResult result = await ReadResultAsync(row, row.Receipt.IntentSha256, row.Receipt.Kind, ct)
                .ConfigureAwait(false) ?? throw new InvalidDataException("Workspace revision is missing its receipt.");
            if (result.Descriptor != expected with { Revision = new(++revision) })
            {
                throw new InvalidDataException("Workspace revision history is inconsistent.");
            }

            if (result.Receipt.PlanDocument is { } planDocument)
            {
                await VerifyPlanAsync(connection, tx, result.Receipt, planDocument, bindings, ct).ConfigureAwait(false);
            }
        }

        while (transition < lifecycle.Length && lifecycle[transition] == revision + 1)
        {
            revision++;
            transition++;
        }

        if (revision != expected.Revision.Value || transition != lifecycle.Length)
        {
            throw new InvalidDataException("Workspace revision lacks committed evidence.");
        }

        foreach (WorkspaceStorageBinding binding in bindings)
        {
            WorkspaceStorageProbe.Require(binding.Domain);
        }
    }

    private async Task VerifyPlanAsync(SqliteConnection connection, SqliteTransaction tx,
        WorkspaceMutationReceipt receipt,
        DocumentId planDocument, ImmutableArray<WorkspaceStorageBinding> bindings, CancellationToken ct)
    {
        byte[] bytes = await EvidenceAsync(planDocument, ct).ConfigureAwait(false);
        if (WorkspaceIdentity.Digest(bytes) != receipt.IntentSha256 ||
            WorkspaceWire.Decode(bytes) is not WorkspaceAdoptionPlan plan || plan.Workspace != receipt.Workspace ||
            plan.Operation != receipt.Operation || plan.ExpectedRevision.Value + 1 != receipt.Revision.Value ||
            plan.Catalog != ReadCatalogIdentity(connection, tx))
        {
            throw new InvalidDataException("Committed adoption plan disagrees with its receipt.");
        }

        using SqliteCommand command = Command(connection, tx,
            static sql =>
                sql.CommandText =
                    "SELECT location,legacy_id FROM deployments WHERE workspace=$id AND operation=$operation;",
            ("$id", WorkspaceIdentity.Encode(plan.Workspace.Value)),
            ("$operation", WorkspaceIdentity.Encode(plan.Operation)));
        using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.GetString(0) != plan.Deployment ||
            reader.GetString(1) != plan.LegacyId)
        {
            throw new InvalidDataException("Committed adoption has a missing or inconsistent deployment placement.");
        }

        foreach (AdoptionBinding entry in plan.Bindings)
        {
            if (!bindings.Any(binding => binding.Id == entry.Id && binding.Domain.Id == entry.Domain &&
                                         binding.Domain.Kind == entry.Kind &&
                                         binding.Domain.Location == entry.Location &&
                                         binding.Domain.Schema == entry.Schema &&
                                         binding.Domain.Capabilities == entry.Capabilities &&
                                         binding.Domain.Mode == WorkspaceStorageMode.Dedicated))
            {
                throw new InvalidDataException("Committed adoption binding differs from the approved plan.");
            }
        }

        WorkspaceStorageProbe.RequireLegacyIdentity(plan.Deployment, plan.LegacyId);
    }

    private async Task<WorkspaceMutationResult> MutateAsync(Guid operation, string intent, WorkspaceMutationKind kind,
        WorkspaceDescriptor next, byte[]? plan, Action<SqliteConnection, SqliteTransaction> change,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string key = WorkspaceIdentity.Encode(operation);
        using FileStream graphLease = Core.Persistence.DeploymentStorageLease.Open(DirectoryPath);
        using SqliteConnection connection = Open(readOnly: false, create: kind == WorkspaceMutationKind.Create);
        using SqliteTransaction
            tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await ReadResultAsync(FindReceipt(connection, tx, key), intent, kind, ct).ConfigureAwait(false) is
            { } replay)
        {
            return replay;
        }

        string workspace = WorkspaceIdentity.Encode(next.Id.Value);
        if (kind == WorkspaceMutationKind.Create)
        {
            using SqliteCommand create = Command(connection, tx,
                static sql =>
                    sql.CommandText =
                        "INSERT INTO workspaces(id,tenant,owner,name,revision) VALUES($id,$tenant,$owner,$name,1);",
                ("$id", workspace), ("$tenant", WorkspaceIdentity.Encode(next.Tenant.Value)),
                ("$owner", WorkspaceIdentity.Encode(next.Owner.Value)), ("$name", next.Name));
            _ = await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            RequireActiveLifecycle(connection, tx, next.Id);
            using SqliteCommand update = Command(connection, tx,
                static sql => sql.CommandText = "UPDATE workspaces SET revision=$new WHERE id=$id AND revision=$old;",
                ("$id", workspace), ("$new", next.Revision.Value), ("$old", next.Revision.Value - 1));
            if (await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            {
                throw new InvalidOperationException("Workspace revision is stale. Inspect and plan again.");
            }
        }

        change(connection, tx);
        await HitAsync("workspace-before-publication", ct).ConfigureAwait(false);
        _ = WorkspaceStorageProbe.Canonical(evidence);
        DocumentStore store = await DocumentStore.InitializeWorkspaceEvidenceAsync(evidence, ct).ConfigureAwait(false);
        DocumentId descriptor =
            (await store.PublishWorkspaceEvidenceAsync(WorkspaceWire.Encode(next), ct).ConfigureAwait(false)).Id;
        DocumentId? planDocument = plan is null
            ? null
            : (await store.PublishWorkspaceEvidenceAsync(plan, ct).ConfigureAwait(false)).Id;
        WorkspaceMutationReceipt receipt = new(operation, next.Id, next.Revision, intent, descriptor, planDocument,
            kind);
        DocumentId receiptId = (await store.PublishWorkspaceEvidenceAsync(WorkspaceWire.Encode(receipt), ct)
            .ConfigureAwait(false)).Id;
        await HitAsync("workspace-after-publication", ct).ConfigureAwait(false);

        using SqliteCommand record = Command(connection, tx, static sql => sql.CommandText = """
                INSERT INTO mutations(operation,workspace,revision,intent,kind,descriptor,plan,receipt)
                VALUES($operation,$workspace,$revision,$intent,$kind,$descriptor,$plan,$receipt);
                """, ("$operation", key), ("$workspace", workspace), ("$revision", next.Revision.Value),
            ("$intent", intent),
            ("$kind", (int)kind), ("$descriptor", descriptor.Value),
            ("$plan", (object?)planDocument?.Value ?? DBNull.Value),
            ("$receipt", receiptId.Value));
        _ = await record.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await HitAsync("workspace-before-commit", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await HitAsync("workspace-after-commit", ct).ConfigureAwait(false);
        return new(next, receipt, receiptId);
    }

    private Task HitAsync(string boundary, CancellationToken ct) => fault?.Invoke(boundary, ct) ?? Task.CompletedTask;

    private async Task<WorkspaceMutationResult?> ReadResultAsync(ReceiptRow? row, string intent,
        WorkspaceMutationKind kind, CancellationToken ct)
    {
        if (row is null)
        {
            return null;
        }

        WorkspaceMutationReceipt receipt = row.Receipt;
        if (receipt.IntentSha256 != intent || receipt.Kind != kind)
        {
            throw new InvalidOperationException(
                "Workspace mutation identity was already committed with different intent.");
        }

        byte[] descriptor = await EvidenceAsync(receipt.DescriptorDocument, ct).ConfigureAwait(false);
        byte[] storedReceipt = await EvidenceAsync(row.Document, ct).ConfigureAwait(false);
        return WorkspaceWire.Decode(descriptor) is not WorkspaceDescriptor value || value.Id != receipt.Workspace ||
               value.Revision != receipt.Revision ||
               WorkspaceWire.Decode(storedReceipt) is not WorkspaceMutationReceipt canonical ||
               canonical != receipt
            ? throw new InvalidDataException("Committed Workspace evidence does not reconcile with SQLite authority.")
            : new(value, receipt, row.Document);
    }

    private async Task<byte[]> EvidenceAsync(DocumentId id, CancellationToken ct)
    {
        _ = WorkspaceStorageProbe.Canonical(evidence);
        using DocumentSession session =
            await DocumentStore.OpenWorkspaceEvidence(evidence).OpenAsync(id, ct: ct).ConfigureAwait(false);
        return session.ExportStoredBytes();
    }

    private static WorkspaceDescriptor Next(WorkspaceDescriptor current, WorkspaceRevision expected) =>
        current with { Revision = new(checked(WorkspaceIdentity.Revision(expected.Value) + 1)) };

    private static string HashParts(params string[] values)
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true);
        foreach (string value in values)
        {
            writer.Write(value);
        }

        return WorkspaceIdentity.Digest(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }
}