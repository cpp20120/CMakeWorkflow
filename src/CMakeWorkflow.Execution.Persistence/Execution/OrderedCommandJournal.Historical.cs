using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.CMake.Execution;

internal sealed partial class OrderedCommandJournal
{
    internal bool IsStagedHistoricalMigration => historicalAuthority && journalPath is not null;

    private static readonly string HistoricalEvents = string.Join(',', Enum.GetValues<HistoricalCounterKind>()
        .Select(HistoricalCounter.EventName));

    private static readonly string HistoricalEnvironment = EnvironmentHash(
        new Dictionary<string, string>(StringComparer.Ordinal)
        { ["LC_ALL"] = "C", ["DEBUGINFOD_URLS"] = "" });

    internal HistoricalScheduleReference ReadHistoricalAdmissionSchedule()
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadOnly, admitHistorical: true);
        using SqliteTransaction tx = BeginHistoricalRead(db);
        return FindHistoricalSchedule(db, tx)
               ?? throw new InvalidDataException("Historical authority requires a retained schedule.");
    }

    internal void EnableHistoricalAuthority(HistoricalScheduleReference binding)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadWrite, admitHistorical: true);
        using SqliteTransaction tx = db.BeginTransaction();
        if (FindHistoricalSchedule(db, tx) != binding)
        {
            throw new InvalidDataException("Historical journal schedule changed during authority admission.");
        }

        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "PRAGMA user_version;";
        if (sql.ExecuteScalar() is 2L)
        {
            return;
        }

        if (Read(db, tx).Count != 0)
        {
            throw new InvalidDataException("Historical authority cannot adopt a journal that has dispatched commands.");
        }

        sql.CommandText = "PRAGMA user_version=2;";
        _ = sql.ExecuteNonQuery();
        tx.Commit();
    }

    internal void PrepareHistoricalMigration(HistoricalDocumentReference receipt)
    {
        if (journalPath is null || !historicalAuthority)
        {
            throw new InvalidOperationException("Historical conversion requires an isolated staged journal.");
        }

        using SqliteConnection db = Open(SqliteOpenMode.ReadWrite, admitHistorical: true);
        using SqliteTransaction tx = db.BeginTransaction();
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = """
                          CREATE TABLE historical_migration(id INTEGER PRIMARY KEY CHECK(id=1),document TEXT NOT NULL,blob TEXT NOT NULL) STRICT;
                          INSERT INTO historical_migration VALUES(1,$document,$blob);
                          CREATE TRIGGER historical_migration_update BEFORE UPDATE ON historical_migration
                          BEGIN SELECT RAISE(ABORT,'Historical migration is immutable'); END;
                          CREATE TRIGGER historical_migration_delete BEFORE DELETE ON historical_migration
                          BEGIN SELECT RAISE(ABORT,'Historical migration is immutable'); END;
                          PRAGMA user_version=2;
                          """;
        Bind(sql, "$document", receipt.Document);
        Bind(sql, "$blob", receipt.Blob);
        _ = sql.ExecuteNonQuery();
        tx.Commit();
    }

    internal HistoricalDocumentReference? FindHistoricalMigration(Action<string>? guard)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadOnly, guard);
        using SqliteTransaction tx = BeginHistoricalRead(db);
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='historical_migration' AND type='table';";
        if (sql.ExecuteScalar() is not 1L)
        {
            return null;
        }

        sql.CommandText = "SELECT document,blob FROM historical_migration WHERE id=1;";
        using SqliteDataReader row = sql.ExecuteReader();
        return row.Read()
            ? new(row.GetString(0), row.GetString(1))
            : throw new InvalidDataException("Historical migration receipt is missing.");
    }

    internal bool IsHistoricalWriter(Action<string>? guard = null)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadOnly, guard, admitHistorical: true);
        using SqliteCommand sql = db.CreateCommand();
        sql.CommandText = "PRAGMA user_version;";
        return sql.ExecuteScalar() is 2L;
    }

    internal IReadOnlyList<Entry> ReadHistoricalDispatch(Action<string>? guard = null)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadOnly, guard);
        using SqliteTransaction tx = BeginHistoricalRead(db);
        return Read(db, tx).AsReadOnly();
    }

    private void RequireHistoricalTail(SqliteConnection db, SqliteTransaction tx, int count, string? digest,
        bool completed)
    {
        if (!historicalAuthority)
        {
            throw new InvalidOperationException("Indexed historical commands require journal version 2.");
        }

        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = """
                          SELECT 1 FROM metadata
                          WHERE id=1 AND directory=$directory AND command_count=$count
                            AND $count=COALESCE((SELECT max(seq) FROM commands),0)
                            AND (($count=0 AND $digest IS NULL) OR EXISTS (
                              SELECT 1 FROM commands WHERE seq=$count AND digest=$digest AND completed=$completed
                                AND ($completed=0 OR (return_code=0 AND timed_out=0))
                            ));
                          """;
        Bind(sql, "$directory", output);
        Bind(sql, "$count", count);
        Bind(sql, "$digest", digest);
        Bind(sql, "$completed", completed ? 1 : 0);
        if (sql.ExecuteScalar() is not 1L)
        {
            throw new InvalidDataException(
                "Historical command journal changed or has an unresolved outcome. Preserve the run for reconciliation.");
        }
    }

    internal Task<byte[]?> VerifyHistoricalDispatchAsync(Entry entry, HistoricalScheduleEvidence? schedule, int ordinal,
        CancellationToken ct)
    {
        return schedule is null || (ordinal >= 0 && ordinal < schedule.Entries.Count &&
                                    MatchesMeasurement(entry.Intent, schedule, ordinal))
            ? VerifyRetainedOutcomeAsync(entry, schedule?.Entries[ordinal].Kind, ct)
            : throw new InvalidDataException("Committed historical command differs from its scheduled measurement.");
    }

    internal sealed record HistoricalEvidence(string Digest, IReadOnlyList<Entry> Entries);

    // Called with the numerical store lease held. This fence commits before the
    // seal reference, so an interruption can leave a frozen journal without a
    // seal. The same verified journal can then finish publication.
    internal async Task<HistoricalEvidence> VerifyHistoricalAsync(HistoricalScheduleReference binding,
        HistoricalScheduleEvidence schedule, IReadOnlyList<HistoricalNumericalObservation> observations, bool freeze,
        CancellationToken ct, Action<string>? guard = null)
    {
        using SqliteConnection db = Open(freeze ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, guard);
        using SqliteTransaction tx = freeze
            ? (SqliteTransaction)await db.BeginTransactionAsync(ct).ConfigureAwait(false)
            : BeginHistoricalRead(db);
        if (FindHistoricalSchedule(db, tx) != binding || observations.Count != schedule.Entries.Count)
        {
            throw new InvalidDataException("Historical journal does not bind the admitted measurement set.");
        }

        Dictionary<string, int> ordinals = new(StringComparer.Ordinal);
        for (int i = 0; i < schedule.Entries.Count; i++)
        {
            ordinals.Add(schedule.Entries[i].Label, i);
        }

        List<Entry> entries = Read(db, tx);
        int next = 0;
        Dictionary<string, string> executables = new(StringComparer.Ordinal);
        using MemoryStream preimage = new();
        using BinaryWriter writer = new(preimage, Encoding.UTF8, leaveOpen: true);
        writer.Write("cmwf-historical-journal-v1");
        writer.Write(binding.Document);
        writer.Write(binding.Blob);
        writer.Write(entries.Count);
        foreach (Entry entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            bool measurement = ordinals.TryGetValue(entry.Intent.Label, out int ordinal);
            byte[]? raw =
                await VerifyRetainedOutcomeAsync(entry, measurement ? schedule.Entries[ordinal].Kind : null, ct, guard)
                    .ConfigureAwait(false);
            if (measurement)
            {
                string profile = schedule.Entries[ordinal].Profile;
                if (ordinal != next++ || !MatchesMeasurement(entry.Intent, schedule, ordinal) ||
                    executables.GetValueOrDefault(profile) != entry.Intent.ExecutableSha256 ||
                    !HistoricalRawNumericalEvidence.Matches(observations[ordinal],
                        HistoricalRawNumericalEvidence.ParseObservation(ordinal, schedule, raw)))
                {
                    throw new InvalidDataException(
                        "Numerical evidence differs from its ordered historical command outcome.");
                }
            }
            else if (entry.Intent.Label.StartsWith("time-", StringComparison.Ordinal) ||
                     entry.Intent.Label.StartsWith("stat-", StringComparison.Ordinal))
            {
                throw new InvalidDataException("The historical journal contains an unscheduled measurement.");
            }

            if (entry.Intent.Label.EndsWith("-build", StringComparison.Ordinal) &&
                entry.Intent.DeclaredOutput is not null)
            {
                string profile = entry.Intent.Label[..^"-build".Length];
                string binary = Path.Combine(output, "build", profile, "dagflow-stress-bench");
                if (entry.Intent.DeclaredOutput == binary)
                {
                    executables.Add(profile, entry.Outcome!.OutputSha256!);
                }
            }

            writer.Write(entry.Digest());
        }

        if (next != schedule.Entries.Count)
        {
            throw new InvalidDataException("Historical journal has missing scheduled outcomes.");
        }

        writer.Flush();
        string digest = Convert.ToHexStringLower(SHA256.HashData(preimage.GetBuffer().AsSpan(0, (int)preimage.Length)));
        CheckHistoricalFence(db, tx, digest, freeze, ct);
        return new(digest, entries.AsReadOnly());
    }

    private static SqliteTransaction BeginHistoricalRead(SqliteConnection db) => db.BeginTransaction(deferred: true);

    private bool MatchesMeasurement(Intent intent, HistoricalScheduleEvidence schedule, int ordinal)
    {
        HistoricalScheduleItem item = schedule.Entries[ordinal];
        string binary = Path.Combine(output, "build", item.Profile, "dagflow-stress-bench");
        string[] invocation =
        [
            "taskset", "-c", schedule.CpuSet, binary, "--workers",
            item.Workers.ToString(CultureInfo.InvariantCulture), "--scenario", item.Scenario
        ];
        string? csv = item.Kind == "stat" ? Path.Combine(output, item.Label + ".csv") : null;
        string[] argv = csv is null
            ? invocation
            : ["perf", "stat", "-x", ";", "-o", csv, "-e", HistoricalEvents, "--", .. invocation];
        return intent.Label == item.Label && intent.WorkingDirectory == output &&
               intent.TimeoutSeconds == schedule.TimeoutSeconds &&
               intent.EnvironmentSha256 == HistoricalEnvironment && intent.DeclaredOutput == csv &&
               intent.Argv.SequenceEqual(argv, StringComparer.Ordinal);
    }

    private async Task<byte[]?> VerifyRetainedOutcomeAsync(Entry entry, string? measurementKind, CancellationToken ct,
        Action<string>? guard = null)
    {
        Intent intent = entry.Intent;
        if (entry.Outcome is not { ReturnCode: 0, TimedOut: false } outcome || !intent.CaptureLogs ||
            string.IsNullOrWhiteSpace(intent.Label) || intent.Label is "." or ".." ||
            intent.Label.IndexOfAny(['/', '\\', '\0']) >= 0)
        {
            throw new InvalidDataException("Historical journal contains an unsuccessful or unresolved command.");
        }

        byte[]? stdout = await VerifyHistoricalFileAsync(Path.Combine(output, "logs", intent.Label + ".stdout"),
            outcome.StdoutSha256, retain: measurementKind == "time", guard, ct).ConfigureAwait(false);
        _ = await VerifyHistoricalFileAsync(Path.Combine(output, "logs", intent.Label + ".stderr"),
            outcome.StderrSha256, retain: false, guard, ct).ConfigureAwait(false);
        byte[]? declared = null;
        if (intent.DeclaredOutput is { } path)
        {
            declared = await VerifyHistoricalFileAsync(path, outcome.OutputSha256, retain: measurementKind == "stat",
                    guard, ct)
                .ConfigureAwait(false);
        }
        else if (outcome.OutputSha256 is not null || measurementKind == "stat")
        {
            throw new InvalidDataException("Historical command outcome has invalid declared output evidence.");
        }

        return measurementKind == "stat" ? declared : stdout;
    }

    internal async Task<string> ReadVerifiedHistoricalStdoutAsync(Entry entry, Action<string>? guard,
        CancellationToken ct)
    {
        if (entry.Outcome is not { ReturnCode: 0, TimedOut: false, StdoutSha256: { } digest })
        {
            throw new InvalidDataException("A verified historical report requires a committed command outcome.");
        }

        string path = Path.Combine(output, "logs", entry.Intent.Label + ".stdout");
        CheckHistoricalFile(path, digest, guard);
        await using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)) != digest)
        {
            throw new InvalidDataException("Historical report stdout differs from its outcome digest.");
        }

        file.Position = 0;
        using StreamReader reader = new(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    private async Task<byte[]?> VerifyHistoricalFileAsync(string path, string? digest, bool retain,
        Action<string>? guard, CancellationToken ct)
    {
        CheckHistoricalFile(path, digest, guard);
        await using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[]? bytes = null;
        byte[] hash;
        if (retain)
        {
            if (file.Length > 1024 * 1024)
            {
                throw new InvalidDataException("Historical measurement output exceeds the raw observation limit.");
            }

            bytes = new byte[(int)file.Length];
            await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            hash = file.Length == bytes.Length
                ? SHA256.HashData(bytes)
                : throw new InvalidDataException("Historical measurement output changed while reading.");
        }
        else
        {
            hash = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
        }

        return Convert.ToHexStringLower(hash) == digest
            ? bytes
            : throw new InvalidDataException("Retained historical command artifact differs from its outcome digest.");
    }

    private void CheckHistoricalFile(string path, string? digest, Action<string>? guard)
    {
        string relative = Path.GetRelativePath(output, path);
        if (!Path.IsPathFullyQualified(path) || Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower))
        {
            throw new InvalidDataException("Historical command artifact path or digest is invalid.");
        }

        guard?.Invoke(path);
        for (string? current = path; current is not null && current != output; current = Path.GetDirectoryName(current))
        {
            ArtifactStoreFiles.RequireUnredirected(current);
        }
    }

    private static void CheckHistoricalFence(SqliteConnection db, SqliteTransaction tx, string digest, bool freeze,
        CancellationToken ct)
    {
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='historical_terminal' AND type='table';";
        if (sql.ExecuteScalar() is 1L)
        {
            sql.CommandText = "SELECT digest FROM historical_terminal WHERE id=1;";
            if (!string.Equals(sql.ExecuteScalar() as string, digest, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Frozen historical journal identity changed.");
            }

            return;
        }

        if (!freeze)
        {
            throw new InvalidDataException("The historical journal has no terminal fence.");
        }

        sql.CommandText = """
                          CREATE TABLE historical_terminal (id INTEGER PRIMARY KEY CHECK(id=1), digest TEXT NOT NULL CHECK(length(digest)=64)) STRICT;
                          INSERT INTO historical_terminal VALUES(1,$digest);
                          """;
        Bind(sql, "$digest", digest);
        _ = sql.ExecuteNonQuery();
        sql.Parameters.Clear();
        sql.CommandText = """
                          CREATE TRIGGER historical_fence_historical_terminal_insert BEFORE INSERT ON historical_terminal
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_historical_terminal_update BEFORE UPDATE ON historical_terminal
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_historical_terminal_delete BEFORE DELETE ON historical_terminal
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_historical_schedule_insert BEFORE INSERT ON historical_schedule
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_historical_schedule_update BEFORE UPDATE ON historical_schedule
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_historical_schedule_delete BEFORE DELETE ON historical_schedule
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_metadata_insert BEFORE INSERT ON metadata
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_metadata_update BEFORE UPDATE ON metadata
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_metadata_delete BEFORE DELETE ON metadata
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_commands_insert BEFORE INSERT ON commands
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_commands_update BEFORE UPDATE ON commands
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_commands_delete BEFORE DELETE ON commands
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_arguments_insert BEFORE INSERT ON arguments
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_arguments_update BEFORE UPDATE ON arguments
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          CREATE TRIGGER historical_fence_arguments_delete BEFORE DELETE ON arguments
                          BEGIN SELECT RAISE(ABORT,'Historical command journal is frozen'); END;
                          """;
        _ = sql.ExecuteNonQuery();
        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }
}