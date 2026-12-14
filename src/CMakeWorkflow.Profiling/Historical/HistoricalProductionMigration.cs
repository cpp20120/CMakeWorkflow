using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Profiling.Historical;

internal static class HistoricalProductionMigration
{
    private const string Format = "cmwf-historical-production-migration-v1";
    private const string JournalFile = "commands.native/journal.sqlite";
    private const string Marker = HistoricalNumericalStore.LegacyMarkerName;
    private const int MaxPlanBytes = 64 * 1024 * 1024;

    private sealed record Plan(string Run, string SourceHash, IReadOnlyList<HistoricalFileDigest> Files);

    private sealed record Legacy(
        Plan Plan,
        HistoricalScheduleEvidence Schedule,
        JsonObject Manifest,
        IReadOnlyList<HistoricalNumericalObservation> Measurements,
        IReadOnlyList<HistoricalSamplingPeriod> Periods);

    internal static bool IsPlan(string path)
    {
        using FileStream file = File.OpenRead(path);
        Span<byte> prefix = stackalloc byte[Format.Length + 1];
        return file.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false) == prefix.Length &&
               prefix[0] == Format.Length && prefix[1..].SequenceEqual(Encoding.UTF8.GetBytes(Format));
    }

    internal static bool CanPlan(string run) =>
        File.Exists(Path.Combine(run, Marker)) && OrderedCommandJournal.Exists(run) &&
        new OrderedCommandJournal(run).FindHistoricalSchedule() is not null;

    internal static async Task<string> PlanAsync(string run, string path, CancellationToken ct)
    {
        run = BuildTreeOwnership.CanonicalPath(run);
        path = External(run, path);
        using FileStream lease = Lock(run);
        Legacy input = await InspectAsync(run, ct);
        byte[] bytes = Encode(input.Plan);
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await DurableByteWriter.WriteAsync(temporary, bytes, ct);
            DurableByteWriter.PublishNewFile(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(temporary + ".tmp");
        }

        return DocumentHash(bytes);
    }

    internal static async Task ApplyAsync(string run, string planPath, string digest, string backup,
        Func<string, Task> fault, CancellationToken ct)
    {
        run = BuildTreeOwnership.CanonicalPath(run);
        planPath = External(run, planPath);
        backup = External(run, backup);
        if (new FileInfo(planPath).Length > MaxPlanBytes)
        {
            throw new InvalidDataException("Historical production migration plan exceeds its length limit.");
        }

        byte[] planBytes = await File.ReadAllBytesAsync(planPath, ct);
        string approval = DocumentHash(planBytes);
        if (!string.Equals(approval, digest, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Historical production migration approval mismatch.");
        }

        Plan approved = Decode(planBytes);
        if (approved.Run != run)
        {
            throw new InvalidDataException("The historical migration plan belongs to another run.");
        }

        using FileStream lease = Lock(run);
        if (HistoricalNumericalStore.IsNativeRun(run))
        {
            (_, VerifiedHistoricalCompletion? completed) =
                await HistoricalNumericalStore.ReadAuthorityAsync(run, null, ct);
            if (completed?.Migration is not { } migration || migration.Approval != approval ||
                migration.SourceHash != approved.SourceHash || migration.Backup != backup)
            {
                throw new InvalidDataException(
                    "Native historical authority belongs to a different migration or admission.");
            }

            await VerifyFilesAsync(backup, approved.Files, ct);
            return;
        }

        Legacy original = await InspectAsync(run, ct);
        if (!planBytes.AsSpan().SequenceEqual(Encode(original.Plan)))
        {
            throw new InvalidDataException("Historical capture changed since the approved plan.");
        }

        if (!Directory.Exists(backup))
        {
            await BackupAsync(run, backup, approved.Files, ct);
        }

        await VerifyFilesAsync(backup, approved.Files, ct);

        string archive = Path.Combine(run, HistoricalNumericalStore.MigrationNamespaceName);
        DocumentStore receipts = await DocumentStore.InitializeHistoricalSeriesAsync(archive, ct);
        string stagedPath = Record(run,
            HistoricalNumericalStore.MigrationNamespaceName + "/staged-" + Guid.NewGuid().ToString("N") + ".sqlite");
        await ArtifactStoreFiles.CopyAsync(Record(backup, JournalFile), stagedPath, ct);

        HistoricalNumericalStore writer = await HistoricalNumericalStore.OpenMigrationAsync(run, stagedPath, true, ct);
        HistoricalAdmissionEvidence admitted = DagFlowHistoricalCapture.Admission(writer, original.Manifest,
            original.Manifest["source_sha256"]!.AsObject(), original.Schedule.SourceIdentity);
        DocumentDescriptor admission = await writer.PublishAdmissionAsync(admitted, ct);
        HistoricalMigrationEvidence receipt = new(approval, approved.SourceHash,
            approved.Files.Single(file => file.Path == Marker).Sha256, new(admission.Id.Value, admission.Blob.Value),
            backup);
        DocumentDescriptor recorded = await receipts.PublishHistoricalSeriesAsync(receipt.Encode(),
            DocumentCodec.HistoricalMigrationCapnp,
            "receipt", ct);
        OrderedCommandJournal journal = new(run, historicalAuthority: true, journalPath: stagedPath);
        journal.PrepareHistoricalMigration(new(recorded.Id.Value, recorded.Blob.Value));

        foreach (HistoricalNumericalObservation[] batch in original.Measurements.Chunk(HistoricalNumericalBatch
                     .MaxObservations))
        {
            _ = await writer.AppendAsync(batch, ct);
        }

        DocumentDescriptor seal = await writer.SealAsync(ct);
        HistoricalResultEvidence result =
            DagFlowHistoricalCapture.CaptureResult(run, original.Manifest, original.Periods, admission, seal);
        _ = await writer.PublishResultAsync(result, ct);
        long finished = DateTimeOffset.Parse(Field(original.Manifest, "finished_utc"), CultureInfo.InvariantCulture)
            .UtcTicks;
        _ = await writer.PublishCompletionAsync(finished, ct);

        await VerifyFilesAsync(run, approved.Files, ct);
        string live = Record(run, JournalFile);
        RequireNoJournalSidecars(live);
        RequireNoJournalSidecars(stagedPath);
        ArtifactStoreFiles.RequireUnredirected(live + ".tmp");
        // The v2 journal and its immutable receipt are visible together at
        // replacement. Before this point the v1 readers still own the run.
        await DurableByteWriter.WriteAsync(live, await File.ReadAllBytesAsync(stagedPath, ct), ct,
            afterFlushed: () => fault("historical-native-before-commit"));
        await fault("historical-native-after-commit");
        (_, VerifiedHistoricalCompletion? terminal) = await HistoricalNumericalStore.ReadAuthorityAsync(run, null, ct);
        if (terminal?.Migration != receipt)
        {
            throw new InvalidDataException("Committed historical migration could not be verified.");
        }
    }

    private static async Task<Legacy> InspectAsync(string run, CancellationToken ct)
    {
        string markerPath = Record(run, Marker);
        JsonObject marker = await ObjectAsync(markerPath, ct);
        if (marker["schemaVersion"]?.GetValue<int>() is not (2 or 3) || Field(marker, "status") != "succeeded")
        {
            throw new InvalidDataException(
                "Migration requires a successful version-2 or version-3 historical completion.");
        }

        OrderedCommandJournal journal = new(run);
        OrderedCommandJournal.HistoricalScheduleReference binding = journal.FindHistoricalSchedule()
                                                                    ?? throw new InvalidDataException(
                                                                        "Run the approved historical schedule migration before converting this completion.");
        RequireNoJournalSidecars(Record(run, JournalFile));
        HistoricalScheduleEvidence schedule = await HistoricalScheduleDocuments.ReadAsync(run, binding, null, ct);
        ParsedRun legacy = await HistoricalHistoryReports.ParseAsync(run, ct)
                           ?? throw new InvalidDataException("Historical completion could not be verified.");
        JsonObject manifest = await ObjectAsync(Record(run, "manifest.json"), ct);
        string[] sourceFiles = [.. manifest["source_sha256"]!.AsObject().Select(pair => "source/" + pair.Key)];
        JsonObject pointers = manifest["diagnostic_frame_pointers"]?.AsObject()
                              ?? throw new InvalidDataException(
                                  "Historical capture lacks retained diagnostic metadata.");

        Dictionary<string, OrderedCommandJournal.Entry> commands = journal.ReadHistoricalDispatch()
            .ToDictionary(entry => entry.Intent.Label, StringComparer.Ordinal);
        HashSet<string> files = new(StringComparer.Ordinal)
        {
            Marker, JournalFile, "manifest.json", "summary.json", "timings.jsonl", "counters.jsonl",
            Relative(run, HistoricalScheduleDocuments.BlobPath(run, binding.Blob)),
            "historical.documents/documents.sqlite"
        };
        files.UnionWith(sourceFiles);
        AddBinaries(manifest["binaries"]!.AsObject());
        AddBinaries(pointers["binaries"]!.AsObject());
        foreach (OrderedCommandJournal.Entry entry in commands.Values)
        {
            _ = await journal.VerifyHistoricalDispatchAsync(entry, null, 0, ct);
            _ = files.Add("logs/" + entry.Intent.Label + ".stdout");
            _ = files.Add("logs/" + entry.Intent.Label + ".stderr");
            if (entry.Intent.DeclaredOutput is { } path)
            {
                _ = files.Add(Relative(run, path));
            }
        }

        List<HistoricalNumericalObservation> numerical = new(schedule.Entries.Count);
        List<JsonObject> timings = [];
        List<JsonObject> counters = [];
        for (int ordinal = 0; ordinal < schedule.Entries.Count; ordinal++)
        {
            HistoricalScheduleItem item = schedule.Entries[ordinal];
            if (!commands.TryGetValue(item.Label, out OrderedCommandJournal.Entry? entry))
            {
                throw new InvalidDataException("A legacy historical measurement lacks a committed outcome.");
            }

            byte[] raw = await journal.VerifyHistoricalDispatchAsync(entry, schedule, ordinal, ct)
                         ?? throw new InvalidDataException(
                             "A legacy historical measurement lacks retained raw output.");
            HistoricalNumericalObservation row = HistoricalNumericalProjection.ParseObservation(ordinal, schedule, raw);
            numerical.Add(row);
            (item.Kind == "time" ? timings : counters).Add(HistoricalNumericalProjection.Row(schedule, row));
        }

        await VerifyRowsAsync(Record(run, "timings.jsonl"), timings, ct);
        await VerifyRowsAsync(Record(run, "counters.jsonl"), counters, ct);
        JsonArray summary = DagFlowHistoricalCapture.Summarize(timings, counters);
        if (!JsonNode.DeepEquals(summary, JsonNode.Parse(await File.ReadAllTextAsync(Record(run, "summary.json"), ct))))
        {
            throw new InvalidDataException("Legacy historical summary differs from its verified raw observations.");
        }

        List<HistoricalSamplingPeriod> periods = [];
        foreach ((string label, JsonNode? value) in manifest["profile_periods"]!.AsObject())
        {
            periods.Add(new(label, false, value!.GetValue<uint>()));
            if (!commands.TryGetValue("fp-record-" + label, out OrderedCommandJournal.Entry? record) ||
                record.Intent.Argv is not
                    ["taskset", "-c", _, "perf", "record", "-o", _, "-e", _, "-c", string period, ..] ||
                !uint.TryParse(period, NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed))
            {
                throw new InvalidDataException("Missing committed frame-pointer sampling period.");
            }

            periods.Add(new(label, true, parsed));
        }

        RequireNoJournalSidecars(Record(run, "historical.documents/documents.sqlite"));
        List<HistoricalFileDigest> digests = new(files.Count);
        foreach (string file in files.Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            digests.Add(new(file, await CommandExecution.Sha256Async(Record(run, file), ct)));
        }

        return new(new(run, legacy.Run.SourceHash, digests), schedule, manifest, numerical, periods);

        void AddBinaries(JsonObject binaries)
        {
            foreach (JsonNode? item in binaries.Select(pair => pair.Value))
            {
                _ = files.Add(Relative(run, Field(item!.AsObject(), "path")));
            }
        }
    }

    private static async Task VerifyRowsAsync(string path, List<JsonObject> expected, CancellationToken ct)
    {
        using StreamReader reader = File.OpenText(path);
        foreach (JsonObject row in expected)
        {
            if (await reader.ReadLineAsync(ct) != row.ToJsonString())
            {
                throw new InvalidDataException("Legacy historical rows differ from their verified raw observations: " +
                                               path);
            }
        }

        if (await reader.ReadLineAsync(ct) is not null)
        {
            throw new InvalidDataException("Legacy historical rows contain extra observations.");
        }
    }

    private static byte[] Encode(Plan plan)
    {
        using MemoryStream stream = new();
        using BinaryWriter bytes = new(stream, Encoding.UTF8, leaveOpen: true);
        bytes.Write(Format);
        bytes.Write(plan.Run);
        bytes.Write(plan.SourceHash);
        bytes.Write(plan.Files.Count);
        foreach (HistoricalFileDigest file in plan.Files)
        {
            bytes.Write(file.Path);
            bytes.Write(file.Sha256);
        }

        return stream.Length <= MaxPlanBytes
            ? stream.ToArray()
            : throw new InvalidDataException("Historical migration plan exceeds its length limit.");
    }

    private static Plan Decode(byte[] frame)
    {
        using MemoryStream stream = new(frame, writable: false);
        using BinaryReader bytes = new(stream, Encoding.UTF8);
        if (bytes.ReadString() != Format)
        {
            throw new InvalidDataException("Unsupported historical migration plan.");
        }

        string run = bytes.ReadString();
        string source = bytes.ReadString();
        int count = bytes.ReadInt32();
        if (count is < 1 or > 500_000)
        {
            throw new InvalidDataException("Invalid historical migration inventory size.");
        }

        List<HistoricalFileDigest> files = new(count);
        string? previous = null;
        for (int i = 0; i < count; i++)
        {
            string path = bytes.ReadString();
            string sha = bytes.ReadString();
            if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigitLower) ||
                (previous is not null && string.CompareOrdinal(previous, path) >= 0))
            {
                throw new InvalidDataException("Invalid historical migration file identity.");
            }

            _ = Record(run, path);
            files.Add(new(path, sha));
            previous = path;
        }

        return stream.Position == stream.Length
            ? new(run, source, files)
            : throw new InvalidDataException("Unexpected bytes after the historical migration plan.");
    }

    private static async Task BackupAsync(string run, string backup, IReadOnlyList<HistoricalFileDigest> files,
        CancellationToken ct)
    {
        string stage = backup + "." + Guid.NewGuid().ToString("N");
        _ = Directory.CreateDirectory(stage);
        try
        {
            foreach (HistoricalFileDigest file in files)
            {
                string target = Record(stage, file.Path);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await ArtifactStoreFiles.CopyAsync(Record(run, file.Path), target, ct);
            }

            await VerifyFilesAsync(stage, files, ct);
            foreach (string directory in Directory.EnumerateDirectories(stage, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length))
            {
                DurableByteWriter.SyncDeploymentDirectory(directory);
            }

            DurableByteWriter.SyncDeploymentDirectory(stage);
            DurableByteWriter.PublishNewDirectory(stage, backup);
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                Directory.Delete(stage, recursive: true);
            }
        }
    }

    private static async Task VerifyFilesAsync(string root, IReadOnlyList<HistoricalFileDigest> files,
        CancellationToken ct)
    {
        foreach (HistoricalFileDigest file in files)
        {
            if (await CommandExecution.Sha256Async(Record(root, file.Path), ct) != file.Sha256)
            {
                throw new InvalidDataException("Historical source or backup differs from the approved file: " +
                                               file.Path);
            }
        }
    }

    private static void RequireNoJournalSidecars(string path)
    {
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
        {
            if (Path.Exists(path + suffix))
            {
                throw new InvalidDataException(
                    "Historical journal must be closed with no SQLite sidecars before conversion.");
            }
        }
    }

    private static FileStream Lock(string run) =>
        File.Open(Record(run, ".historical-capture.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static string External(string run, string path)
    {
        string absolute = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(run, absolute);
        return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
               Path.IsPathRooted(relative)
            ? Record(Path.GetDirectoryName(absolute)!, Path.GetFileName(absolute))
            : throw new ArgumentException("Historical migration outputs must be outside the run directory.");
    }

    private static string Relative(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        _ = Record(root, relative);
        return relative;
    }

    private static string Record(string root, string relative)
    {
        if (relative.Contains('\\', StringComparison.Ordinal) || relative.Contains(':', StringComparison.Ordinal) ||
            relative.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new InvalidDataException("Invalid historical migration path: " + relative);
        }

        string path = Path.Combine(root, relative);
        // Inspect every component, including an external backup's parents.
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            ArtifactStoreFiles.RequireUnredirected(current);
        }

        return path;
    }

    private static async Task<JsonObject> ObjectAsync(string path, CancellationToken ct) =>
        JsonNode.Parse(await File.ReadAllTextAsync(path, ct))?.AsObject()
        ?? throw new InvalidDataException("Invalid historical evidence: " + path);

    private static string Field(JsonObject value, string name) =>
        value[name]?.GetValue<string>() ?? throw new InvalidDataException("Missing historical evidence: " + name);

    private static string DocumentHash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}