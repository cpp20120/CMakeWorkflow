using Capnp.Managed;
using CMakeWorkflow.Core.Persistence;
using ControllerWire = Capnp.Generated.ExperimentController.ControllerPlan;
using EcosystemLock = Capnp.Generated.ManagedToolchain.EcosystemEnvironmentLock;
using ManagedLock = Capnp.Generated.ManagedToolchain.EnvironmentLock;
using NativeLock = Capnp.Generated.NativeToolchain.ExecutionLock;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

internal static class WorkspaceStorageProbe
{
    internal static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(WorkspaceIdentity.RequireText(path)));

    internal static string Canonical(string path)
    {
        string full = Normalize(path);
        for (string? part = full; part is not null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                {
                    throw new InvalidDataException("Redirected or special storage root: " + part);
                }
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
        }

        return full;
    }

    internal static bool Contains(string root, string path) =>
        string.Equals(root, path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static bool Overlaps(string first, string second) => Contains(first, second) || Contains(second, first);

    internal static (string Schema, WorkspaceStorageCapabilities Capabilities) Observe(WorkspaceStorageKind kind,
        string path, ReadOnlySpan<byte> ownedCheckpoint = default)
    {
        _ = Canonical(path);
        DeploymentStorageLease.RequireAvailable(path, ownedCheckpoint);
        return kind switch
        {
            WorkspaceStorageKind.ExecutionLedger => Ledger(path),
            WorkspaceStorageKind.DocumentStore => Documents(path, campaign: false),
            WorkspaceStorageKind.IndexedCas => Indexed(path),
            WorkspaceStorageKind.Lore when Directory.Exists(Canonical(Path.Combine(path, "lore", ".lore"))) &&
                                           Directory.Exists(Canonical(Path.Combine(path, "manifests"))) => (
                "lore-snapshot-v1", WorkspaceStorageCapabilities.Provenance),
            WorkspaceStorageKind.ManagedTooling when Tooling(path) => ("managed-tool-lock-v1",
                WorkspaceStorageCapabilities.Provenance),
            WorkspaceStorageKind.EnvironmentState when
                Guid.TryParseExact(ReadSmall(path, 64).Trim(), "N", out Guid id) &&
                id != Guid.Empty => ("host-id-v1", WorkspaceStorageCapabilities.Provenance),
            WorkspaceStorageKind.History => History(path),
            WorkspaceStorageKind.Pipeline => Pipeline(path),
            WorkspaceStorageKind.Controller when Controller(path) => ("experiment-native-v4",
                WorkspaceStorageCapabilities.Controller),
            WorkspaceStorageKind.Campaign => Documents(path, campaign: true),
            WorkspaceStorageKind.None or WorkspaceStorageKind.Lore or WorkspaceStorageKind.ManagedTooling or
                WorkspaceStorageKind.EnvironmentState or WorkspaceStorageKind.Controller => throw Unsupported(path),
            _ => throw Unsupported(path)
        };
    }

    internal static void Require(WorkspaceStorageDomain domain, ReadOnlySpan<byte> ownedCheckpoint = default)
    {
        if (Observe(domain.Kind, domain.Location, ownedCheckpoint) != (domain.Schema, domain.Capabilities))
        {
            throw new InvalidDataException("Registered storage schema or capabilities changed: " + domain.Location);
        }
    }

    internal static void RequireLegacyIdentity(string deployment, string legacy)
    {
        string path = Path.Combine(deployment, ".cmakeworkflow", "operations.sqlite", "execution-v2.sqlite");
        _ = Ledger(path);
        using SqliteConnection connection = ReadDatabase(path);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM workspace_identity;";
        if (command.ExecuteScalar() is not string observed || observed != legacy)
        {
            throw new InvalidDataException("Adopted execution identity has changed.");
        }
    }

    private static (string, WorkspaceStorageCapabilities) Ledger(string path)
    {
        (long app, long version) = Database(path, "workspace_identity");
        return ((app == 0x434d5742 && version is >= 9 and <= 13) || (app == 0x434d574d && version is 12 or 13))
            ? (FormattableString.Invariant($"binary-{version}"), WorkspaceStorageCapabilities.Execution)
            : throw Unsupported(path);
    }

    private static (string, WorkspaceStorageCapabilities) Documents(string path, bool campaign)
    {
        (long app, long version) = Database(Path.Combine(path, "documents.sqlite"), "documents");
        string format = ReadSmall(Path.Combine(path, ".cas-format"), 64);
        bool supported = campaign ? version is >= 6 and <= 9 : version is (>= 2 and <= 5) or (>= 10 and <= 13);
        if (app != 0x434d5744 || !supported ||
            format is not ("cmakeworkflow-artifact-cas-v2" or "cmakeworkflow-artifact-cas-v3"))
        {
            throw Unsupported(path);
        }

        WorkspaceStorageCapabilities capabilities = WorkspaceStorageCapabilities.Documents;
        if (format == "cmakeworkflow-artifact-cas-v3")
        {
            capabilities |= Indexed(path, allowDocuments: true).Item2;
        }

        return (FormattableString.Invariant($"document-catalog-{version}"), capabilities);
    }

    private static (string, WorkspaceStorageCapabilities) Indexed(string path, bool allowDocuments = false) =>
        ReadSmall(Path.Combine(path, ".cas-format"), 64) != "cmakeworkflow-artifact-cas-v3" ||
        (!allowDocuments && File.Exists(Canonical(Path.Combine(path, "documents.sqlite"))))
            ? throw Unsupported(path)
            : Database(Path.Combine(path, "actions", "index.sqlite")) switch
            {
                (0x434d5741, 1) => ("indexed-cas-v3",
                    WorkspaceStorageCapabilities.IndexedContent | WorkspaceStorageCapabilities.ActionCache),
                (0x434d5741, 2) => ("indexed-corpus-v2",
                    WorkspaceStorageCapabilities.IndexedContent | WorkspaceStorageCapabilities.Corpus),
                _ => throw Unsupported(path)
            };

    private static (string, WorkspaceStorageCapabilities) History(string path)
    {
        (long app, long version) = Database(path, "runs", "nodes", "measurements", "artifacts");
        return app == 0 && version is 7 or 8
            ? (FormattableString.Invariant($"history-{version}"), WorkspaceStorageCapabilities.Provenance)
            : throw Unsupported(path);
    }

    private static (string, WorkspaceStorageCapabilities) Pipeline(string path) =>
        Database(path, "pipeline_manifests", "pipeline_runs") == (0x434d5750, 5)
            ? ("pipeline-5", WorkspaceStorageCapabilities.Controller)
            : throw Unsupported(path);

    private static bool Controller(string path)
    {
        bool recognized = false;
        foreach (string entry in Directory.EnumerateDirectories(path))
        {
            string name = Path.GetFileName(entry);
            if (name.Length != 64 || !name.All(char.IsAsciiHexDigitUpper))
            {
                continue;
            }

            string plan = Canonical(Path.Combine(entry, "plan.capnp"));
            if (!File.Exists(plan) ||
                ControllerWire.ReadRoot(FrameCodec.Read(ReadBounded(plan, 1024 * 1024))).Version != 4)
            {
                throw Unsupported(entry);
            }

            string pipeline = Canonical(Path.Combine(entry, "pipeline.db"));
            if (File.Exists(pipeline))
            {
                _ = Pipeline(pipeline);
            }

            recognized = true;
        }

        return recognized;
    }

    private static bool Tooling(string path)
    {
        string manifests = Canonical(Path.Combine(path, "manifests"));
        if (!Directory.Exists(manifests))
        {
            return false;
        }

        bool recognized = false;
        foreach (string file in Directory.EnumerateFiles(manifests, "*.capnp"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            bool native = name.EndsWith(".native", StringComparison.Ordinal);
            bool ecosystem = name.EndsWith(".ecosystem", StringComparison.Ordinal);
            string hash = ecosystem ? name[..^10] : native ? name[..^7] : name;
            if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigitLower) || !ToolLockVersion(file, native, ecosystem))
            {
                throw Unsupported(file);
            }

            recognized = true;
        }

        return recognized;
    }

    private static bool ToolLockVersion(string path, bool native, bool ecosystem)
    {
        MessageReader frame = FrameCodec.Read(ReadBounded(path, 1024 * 1024));
        if (ecosystem)
        {
            return EcosystemLock.ReadRoot(frame).FormatVersion == 1;
        }

        if (native)
        {
            NativeLock.Reader current = NativeLock.ReadRoot(frame);
            return current.FormatVersion == 1 && current.Portable.FormatVersion == 1;
        }

        ManagedLock.Reader historical = ManagedLock.ReadRoot(frame);
        return historical.FormatVersion == 1 && historical.SchemaVersion == 2;
    }

    private static string ReadSmall(string path, int maximum) =>
        System.Text.Encoding.UTF8.GetString(ReadBounded(path, maximum));

    private static byte[] ReadBounded(string path, int maximum)
    {
        using FileStream stream = File.OpenRead(Canonical(path));
        if (stream.Length is < 1 || stream.Length > maximum)
        {
            throw Unsupported(path);
        }

        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static (long, long) Database(string path, params string[] tables)
    {
        using SqliteConnection connection = ReadDatabase(path);
        foreach (string table in tables)
        {
            using SqliteCommand check = connection.CreateCommand();
            check.CommandText = "SELECT 1 FROM sqlite_schema WHERE name=$name AND type='table';";
            _ = check.Parameters.AddWithValue("$name", table);
            if (check.ExecuteScalar() is null)
            {
                throw Unsupported(path);
            }
        }

        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT application_id,user_version FROM pragma_application_id,pragma_user_version;";
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetInt64(1)) : throw Unsupported(path);
    }

    internal static void RequireQuiescentDatabase(string path)
    {
        _ = Canonical(path);
        foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
        {
            if (Path.Exists(Canonical(path + suffix)))
            {
                throw new InvalidDataException("Storage database is not quiescent: " + path);
            }
        }
    }

    private static SqliteConnection ReadDatabase(string path)
    {
        RequireQuiescentDatabase(path);
        SQLitePCL.Batteries.Init();
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            // The caller has rejected sidecars. Immutable URI inspection does
            // not create WAL/SHM files for a checkpointed database in WAL mode.
            DataSource = new Uri(path).AbsoluteUri + "?immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static InvalidDataException Unsupported(string path) =>
        new("Unsupported storage layout or schema: " + path);
}