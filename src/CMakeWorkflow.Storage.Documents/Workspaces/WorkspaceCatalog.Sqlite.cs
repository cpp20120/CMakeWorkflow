using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public sealed partial class WorkspaceCatalog
{
    private const int ApplicationId = 0x434d5757;

    private const string Schema = """
                                  CREATE TABLE catalog_identity(singleton INTEGER PRIMARY KEY CHECK(singleton=1), id TEXT NOT NULL UNIQUE) STRICT;
                                  CREATE TABLE workspaces(
                                      id TEXT PRIMARY KEY, tenant TEXT NOT NULL, owner TEXT NOT NULL, name TEXT NOT NULL,
                                      revision INTEGER NOT NULL CHECK(revision>0)
                                  ) STRICT;
                                  CREATE TABLE mutations(
                                      operation TEXT PRIMARY KEY, workspace TEXT NOT NULL REFERENCES workspaces(id),
                                      revision INTEGER NOT NULL CHECK(revision>0), intent TEXT NOT NULL CHECK(length(intent)=64),
                                      kind INTEGER NOT NULL CHECK(kind IN (1,2,3)), descriptor TEXT NOT NULL CHECK(length(descriptor)=64),
                                      plan TEXT CHECK(length(plan)=64), receipt TEXT NOT NULL CHECK(length(receipt)=64),
                                      CHECK((kind=3)=(plan IS NOT NULL)), UNIQUE(workspace,revision)
                                  ) STRICT;
                                  CREATE TABLE deployments(
                                      workspace TEXT PRIMARY KEY REFERENCES workspaces(id), location TEXT NOT NULL UNIQUE,
                                      legacy_id TEXT NOT NULL UNIQUE, operation TEXT NOT NULL UNIQUE REFERENCES mutations(operation) DEFERRABLE INITIALLY DEFERRED
                                  ) STRICT;
                                  CREATE TABLE domains(
                                      id TEXT PRIMARY KEY, kind INTEGER NOT NULL CHECK(kind BETWEEN 1 AND 10), location TEXT NOT NULL UNIQUE,
                                      schema_name TEXT NOT NULL, capabilities INTEGER NOT NULL CHECK(capabilities>0),
                                      tenant TEXT NOT NULL, authority TEXT NOT NULL, mode INTEGER NOT NULL CHECK(mode IN (1,2)),
                                      share_contract TEXT, CHECK((mode=2)=(share_contract IS NOT NULL))
                                  ) STRICT;
                                  CREATE TABLE bindings(
                                      id TEXT PRIMARY KEY, workspace TEXT NOT NULL REFERENCES workspaces(id), domain TEXT NOT NULL REFERENCES domains(id),
                                      UNIQUE(workspace,domain)
                                  ) STRICT;
                                  CREATE INDEX bindings_by_domain ON bindings(domain);
                                  CREATE TRIGGER dedicated_binding BEFORE INSERT ON bindings
                                      WHEN (SELECT mode FROM domains WHERE id=NEW.domain)=1 AND EXISTS(SELECT 1 FROM bindings WHERE domain=NEW.domain)
                                      BEGIN SELECT RAISE(ABORT,'Dedicated storage already has a Workspace binding'); END;
                                  PRAGMA application_id=1129142103;
                                  PRAGMA user_version=1;
                                  """;

    private const string DescriptorQuery = "SELECT id,tenant,owner,name,revision FROM workspaces";

    private const string DomainColumns =
        "d.id,d.kind,d.location,d.schema_name,d.capabilities,d.tenant,d.authority,d.mode,d.share_contract";

    private const string ReceiptQuery =
        "SELECT operation,workspace,revision,intent,kind,descriptor,plan,receipt FROM mutations";

    private sealed record ReceiptRow(WorkspaceMutationReceipt Receipt, DocumentId Document);

    private SqliteConnection Open(bool readOnly, bool create = false)
    {
        _ = WorkspaceStorageProbe.Canonical(database);
        _ = WorkspaceStorageProbe.Canonical(database + "-journal");
        if (Path.Exists(database + "-wal") || Path.Exists(database + "-shm"))
        {
            throw new InvalidDataException("Workspace catalog requires its rollback-journal layout.");
        }

        if (create)
        {
            _ = OperatingSystem.IsWindows()
                ? Directory.CreateDirectory(DirectoryPath)
                : Directory.CreateDirectory(DirectoryPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        SQLitePCL.Batteries.Init();
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = readOnly ? SqliteOpenMode.ReadOnly :
                create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false,
            ForeignKeys = true
        }.ToString());
        try
        {
            connection.Open();
            if (!readOnly)
            {
                using SqliteCommand durability = Command(connection, null,
                    static sql => sql.CommandText = "PRAGMA synchronous=FULL;");
                _ = durability.ExecuteNonQuery();
            }

            if (readOnly || !create)
            {
                CheckSchema(connection, null, initialize: false);
            }
            else
            {
                using SqliteTransaction tx = connection.BeginTransaction(deferred: false);
                CheckSchema(connection, tx, initialize: true);
                tx.Commit();
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteTransaction BeginRead(SqliteConnection connection) =>
        connection.BeginTransaction(deferred: true);

    private static void CheckSchema(SqliteConnection connection, SqliteTransaction? tx, bool initialize)
    {
        using SqliteCommand identity = Command(connection, tx,
            static sql => sql.CommandText = """
                                            SELECT application_id,user_version,(SELECT count(*) FROM sqlite_schema),
                                                (SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN
                                                    ('retention_commands','retention_policies','retention_activations','retention_holds')),
                                                (SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('collection_plans','collection_receipts')),
                                                (SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('collection_executions','collection_execution_units')),
                                                (SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='workspace_lifecycle')
                                            FROM pragma_application_id,pragma_user_version;
                                            """);
        using SqliteDataReader reader = identity.ExecuteReader();
        _ = reader.Read();
        long app = reader.GetInt64(0);
        long version = reader.GetInt64(1);
        bool empty = reader.GetInt64(2) == 0;
        long retentionTables = reader.GetInt64(3);
        long collectionTables = reader.GetInt64(4);
        long executionTables = reader.GetInt64(5);
        long lifecycleTables = reader.GetInt64(6);
        reader.Close();
        if (app == ApplicationId && ((lifecycleTables == 0 && version < 5 &&
                                      ((version == 1 && retentionTables == 0 && collectionTables == 0 &&
                                        executionTables == 0) ||
                                       (version == 2 && retentionTables == 4 && collectionTables == 0 &&
                                        executionTables == 0) ||
                                       (version == 3 && retentionTables == 4 && collectionTables == 2 &&
                                        executionTables == 0) ||
                                       (version == 4 && retentionTables == 4 && collectionTables == 2 &&
                                        executionTables == 2))) ||
                                     (version == 5 && retentionTables == 4 && collectionTables == 2 &&
                                      executionTables == 2 && lifecycleTables == 1)))
        {
            return;
        }

        if (!initialize || app != 0 || version != 0 || !empty)
        {
            throw new InvalidDataException("Unknown Workspace catalog identity or schema.");
        }

        using SqliteCommand schema = Command(connection, tx, static sql => sql.CommandText = Schema);
        _ = schema.ExecuteNonQuery();
        using SqliteCommand seed = Command(connection, tx,
            static sql => sql.CommandText = "INSERT INTO catalog_identity(singleton,id) VALUES(1,$id);",
            ("$id", WorkspaceIdentity.Encode(Guid.NewGuid())));
        _ = seed.ExecuteNonQuery();
    }

    internal Guid CatalogIdentity(bool recover = false)
    {
        using SqliteConnection connection = Open(readOnly: !recover || !File.Exists(database + "-journal"));
        return ReadCatalogIdentity(connection, null);
    }

    private static Guid ReadCatalogIdentity(SqliteConnection connection, SqliteTransaction? tx)
    {
        using SqliteCommand command = Command(connection, tx,
            static sql => sql.CommandText = "SELECT id FROM catalog_identity WHERE singleton=1;");
        return WorkspaceIdentity.Parse(command.ExecuteScalar() as string);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx,
        Action<SqliteCommand> configure,
        params (string Name, object Value)[] parameters)
    {
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = tx;
        configure(command);
        foreach ((string name, object value) in parameters)
        {
            _ = command.Parameters.AddWithValue(name, value);
        }

        return command;
    }

    private static WorkspaceDescriptor ReadWorkspace(SqliteConnection connection, SqliteTransaction? tx, WorkspaceId id)
    {
        using SqliteCommand command = Command(connection, tx,
            static sql => sql.CommandText = DescriptorQuery + " WHERE id=$id;",
            ("$id", WorkspaceIdentity.Encode(id.Value)));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read()
            ? ReadDescriptor(reader)
            : throw new KeyNotFoundException("Workspace identity is not registered.");
    }

    private static WorkspaceDescriptor ReadDescriptor(SqliteDataReader reader) => new(
        new(WorkspaceIdentity.Parse(reader.GetString(0))), new(WorkspaceIdentity.Parse(reader.GetString(1))),
        new(WorkspaceIdentity.Parse(reader.GetString(2))), reader.GetString(3), new(reader.GetInt64(4)));

    private static ReceiptRow? FindReceipt(SqliteConnection connection, SqliteTransaction? tx, string operation)
    {
        using SqliteCommand command = Command(connection, tx,
            static sql => sql.CommandText = ReceiptQuery + " WHERE operation=$operation;", ("$operation", operation));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? ReadReceipt(reader) : null;
    }

    private static ReceiptRow ReadReceipt(SqliteDataReader reader) => new(new(
        WorkspaceIdentity.Parse(reader.GetString(0)), new(WorkspaceIdentity.Parse(reader.GetString(1))),
        new(reader.GetInt64(2)),
        reader.GetString(3), new DocumentId(reader.GetString(5)),
        reader.IsDBNull(6) ? null : new DocumentId(reader.GetString(6)),
        (WorkspaceMutationKind)reader.GetInt32(4)), new(reader.GetString(7)));

    private static WorkspaceStorageDomain ReadDomain(SqliteDataReader reader, int i) => new(
        new(WorkspaceIdentity.Parse(reader.GetString(i))), (WorkspaceStorageKind)reader.GetInt32(i + 1),
        reader.GetString(i + 2),
        reader.GetString(i + 3), (WorkspaceStorageCapabilities)reader.GetInt32(i + 4),
        new(WorkspaceIdentity.Parse(reader.GetString(i + 5))),
        new(WorkspaceIdentity.Parse(reader.GetString(i + 6))), (WorkspaceStorageMode)reader.GetInt32(i + 7),
        reader.IsDBNull(i + 8) ? null : reader.GetString(i + 8));

    private static ImmutableArray<WorkspaceStorageBinding> ReadBindings(SqliteConnection connection,
        SqliteTransaction? tx, WorkspaceId workspace,
        int limit = -1)
    {
        using SqliteCommand command = Command(connection, tx,
            static sql => sql.CommandText = "SELECT b.id," + DomainColumns +
                                            " FROM bindings b JOIN domains d ON d.id=b.domain WHERE b.workspace=$id ORDER BY d.location LIMIT $limit;",
            ("$id", WorkspaceIdentity.Encode(workspace.Value)), ("$limit", limit));
        using SqliteDataReader reader = command.ExecuteReader();
        ImmutableArray<WorkspaceStorageBinding>.Builder bindings =
            ImmutableArray.CreateBuilder<WorkspaceStorageBinding>();
        while (reader.Read())
        {
            bindings.Add(new(new(WorkspaceIdentity.Parse(reader.GetString(0))), workspace, ReadDomain(reader, 1)));
        }

        return bindings.ToImmutable();
    }

    private static void ValidateContract(WorkspaceStorageDomain domain)
    {
        _ = WorkspaceIdentity.Encode(domain.Id.Value);
        _ = WorkspaceIdentity.Encode(domain.Tenant.Value);
        _ = WorkspaceIdentity.Encode(domain.Authority.Value);
        _ = WorkspaceIdentity.RequireText(domain.Schema, 128);
        if (domain.Kind == WorkspaceStorageKind.None || !Enum.IsDefined(domain.Kind) ||
            domain.Mode is not (WorkspaceStorageMode.Dedicated or WorkspaceStorageMode.Shared) ||
            domain.Mode == WorkspaceStorageMode.Shared !=
            (domain.ShareContract is not null))
        {
            throw new InvalidDataException(
                "Shared storage requires an explicit contract and dedicated storage forbids one.");
        }

        if (domain.ShareContract is { } contract)
        {
            _ = WorkspaceIdentity.RequireText(contract, 256);
            if (domain.Capabilities.HasFlag(WorkspaceStorageCapabilities.Corpus) ||
                domain.Kind is not (WorkspaceStorageKind.DocumentStore or WorkspaceStorageKind.IndexedCas
                    or WorkspaceStorageKind.Lore
                    or WorkspaceStorageKind.ManagedTooling or WorkspaceStorageKind.History
                    or WorkspaceStorageKind.Campaign))
            {
                throw new InvalidDataException("This storage authority requires dedicated placement.");
            }
        }
    }

    private static void RequireDeploymentPlacement(SqliteConnection connection, SqliteTransaction tx,
        WorkspaceAdoptionPlan plan)
    {
        using SqliteCommand command = Command(connection, tx,
            static sql => sql.CommandText = "SELECT location FROM domains UNION ALL SELECT location FROM deployments;");
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (WorkspaceStorageProbe.Overlaps(reader.GetString(0), plan.Deployment))
            {
                throw new InvalidOperationException("Deployment overlaps an existing registered storage placement.");
            }
        }
    }

    private void AddBinding(SqliteConnection connection, SqliteTransaction tx, WorkspaceDescriptor workspace,
        StorageBindingId binding, WorkspaceStorageDomain domain)
    {
        ValidateContract(domain);
        _ = WorkspaceStorageProbe.Canonical(domain.Location);
        if (domain.Tenant != workspace.Tenant ||
            (domain.Mode == WorkspaceStorageMode.Dedicated && domain.Authority != workspace.Owner) ||
            WorkspaceStorageProbe.Overlaps(DirectoryPath, domain.Location))
        {
            throw new InvalidOperationException(
                "Storage placement or administrative authority conflicts with the Workspace.");
        }

        string workspaceKey = WorkspaceIdentity.Encode(workspace.Id.Value);
        string domainKey = WorkspaceIdentity.Encode(domain.Id.Value);
        using (SqliteCommand placements = Command(connection, tx,
                   static sql => sql.CommandText = "SELECT workspace,location FROM deployments;"))
        using (SqliteDataReader owners = placements.ExecuteReader())
        {
            while (owners.Read())
            {
                string placement = owners.GetString(1);
                if (WorkspaceStorageProbe.Contains(domain.Location, placement) ||
                    (owners.GetString(0) != workspaceKey && WorkspaceStorageProbe.Contains(placement, domain.Location)))
                {
                    throw new InvalidOperationException("Storage root conflicts with an adopted deployment boundary.");
                }
            }
        }

        bool exists = false;
        using (SqliteCommand select = Command(connection, tx,
                   static sql => sql.CommandText = "SELECT " + DomainColumns + " FROM domains d;"))
        using (SqliteDataReader rows = select.ExecuteReader())
        {
            while (rows.Read())
            {
                WorkspaceStorageDomain prior = ReadDomain(rows, 0);
                if (prior.Id == domain.Id)
                {
                    if (prior != domain || domain.Mode != WorkspaceStorageMode.Shared)
                    {
                        throw new InvalidOperationException(
                            "Storage domain already has a different identity, location, or binding contract.");
                    }

                    exists = true;
                }
                else if (WorkspaceStorageProbe.Overlaps(prior.Location, domain.Location))
                {
                    throw new InvalidOperationException("Storage root overlaps a different registered storage domain.");
                }
            }
        }

        if (!exists)
        {
            using SqliteCommand add = Command(connection, tx, static sql => sql.CommandText = """
                    INSERT INTO domains(id,kind,location,schema_name,capabilities,tenant,authority,mode,share_contract)
                    VALUES($id,$kind,$location,$schema,$caps,$tenant,$authority,$mode,$share);
                    """, ("$id", domainKey), ("$kind", (int)domain.Kind), ("$location", domain.Location),
                ("$schema", domain.Schema),
                ("$caps", (int)domain.Capabilities), ("$tenant", WorkspaceIdentity.Encode(domain.Tenant.Value)),
                ("$authority", WorkspaceIdentity.Encode(domain.Authority.Value)), ("$mode", (int)domain.Mode),
                ("$share", (object?)domain.ShareContract ?? DBNull.Value));
            _ = add.ExecuteNonQuery();
        }

        using SqliteCommand bind = Command(connection, tx,
            static sql =>
                sql.CommandText =
                    "INSERT INTO bindings(id,workspace,domain) VALUES($id,$workspace,$domain) ON CONFLICT DO NOTHING;",
            ("$id", WorkspaceIdentity.Encode(binding.Value)), ("$workspace", workspaceKey), ("$domain", domainKey));
        if (bind.ExecuteNonQuery() != 1)
        {
            throw new InvalidOperationException("Storage binding identity or Workspace membership already exists.");
        }
    }
}