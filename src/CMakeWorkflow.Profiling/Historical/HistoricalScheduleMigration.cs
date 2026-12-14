using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Profiling.Historical;

internal static class HistoricalScheduleMigration
{
    private static readonly string[] Required =
        ["manifest.json", "schedule.json", Path.Combine("commands.native", "journal.sqlite")];

    private const string Completion = "historical-completion.json";

    internal static async Task<string> PlanAsync(string run, string path, CancellationToken ct)
    {
        run = Path.GetFullPath(run);
        path = External(run, path);
        using FileStream lease = Lock(run);
        OrderedCommandJournal journal = new(run);
        if (journal.FindHistoricalSchedule() is not null)
        {
            throw new InvalidDataException("Historical capture already has a retained typed schedule.");
        }

        _ = await PrepareAsync(run, journal, ct);
        byte[] bytes = await InspectAsync(run, run, ct);
        await PublishAsync(path, bytes, ct);
        return Hash(bytes);
    }

    internal static async Task ApplyAsync(string run, string planPath, string digest, string backup,
        Func<string, Task> fault, CancellationToken ct)
    {
        run = Path.GetFullPath(run);
        backup = External(run, backup);
        planPath = External(run, planPath);
        if (new FileInfo(planPath).Length > 16_384)
        {
            throw new InvalidDataException("Historical schedule migration plan exceeds its length limit.");
        }

        byte[] plan = await File.ReadAllBytesAsync(planPath, ct);
        string approval = Hash(plan);
        if (!string.Equals(approval, digest, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Historical schedule migration approval mismatch.");
        }

        using FileStream lease = Lock(run);
        OrderedCommandJournal journal = new(run);
        OrderedCommandJournal.HistoricalScheduleReference? binding = journal.FindHistoricalSchedule();
        if (binding is null)
        {
            byte[] currentPlan = await InspectAsync(run, run, ct);
            if (!plan.AsSpan().SequenceEqual(currentPlan))
            {
                throw new InvalidDataException("Historical capture changed since the approved plan.");
            }

            HistoricalScheduleEvidence schedule = await PrepareAsync(run, journal, ct);
            if (!Directory.Exists(backup))
            {
                await BackupAsync(run, backup, ct);
            }

            await VerifyBackupAsync(run, backup, plan, ct);
            binding = (await HistoricalScheduleDocuments.PublishAsync(run, schedule, ct)) with { Approval = approval };
            await fault("historical-schedule-before-commit");
            ct.ThrowIfCancellationRequested();
            journal.BindHistoricalSchedule(binding, schedule.PublicSha256);
            await fault("historical-schedule-after-commit");
        }
        else
        {
            if (binding.Approval != approval)
            {
                throw new InvalidDataException("Retained historical schedule belongs to another admission.");
            }

            await VerifyBackupAsync(run, backup, plan, ct);
        }

        OrderedCommandJournal.HistoricalScheduleReference reopened =
            new OrderedCommandJournal(run).FindHistoricalSchedule()
            ?? throw new InvalidDataException("Committed historical schedule reference cannot be reopened.");
        if (reopened != binding)
        {
            throw new InvalidDataException("Historical schedule receipt changed.");
        }

        _ = await HistoricalScheduleDocuments.ReadAsync(run, reopened, null, ct);
    }

    private static async Task<HistoricalScheduleEvidence> PrepareAsync(string run, OrderedCommandJournal journal,
        CancellationToken ct)
    {
        JsonObject manifest = await ReadObjectAsync(run, "manifest.json", ct);
        JsonObject schedule = await ReadObjectAsync(run, "schedule.json", ct);
        JsonNode identity = schedule["identity"] ??
                            throw new InvalidDataException("Historical schedule has no recorded identity.");
        if (manifest["native_command_journal_version"]?.GetValue<int>() != 1 ||
            manifest["schedule_sha256"]?.GetValue<string>() is not { } publicSha ||
            manifest["cpus"]?.GetValue<string>() is not { } cpus ||
            manifest["jobs"]?.GetValue<int>() is not { } jobs)
        {
            throw new InvalidDataException(
                "Migration requires a version-2 schedule, ordered command journal and recorded execution conditions.");
        }

        DagFlowHistoricalOptions options = new(run, run, identity["timingTrials"]!.GetValue<int>(),
            identity["statTrials"]!.GetValue<int>(), jobs, true, identity["algorithm"]!.GetValue<string>(),
            [identity["seed"]!.GetValue<uint>()], identity["strategy"]!.GetValue<string>(),
            identity["scope"]!.GetValue<string>());
        string source = identity["sourceIdentity"]!.GetValue<string>();
        string recorded = HistoricalSchedule.Hash((manifest["source_sha256"]
                                                   ?? throw new InvalidDataException(
                                                       "Historical source provenance is missing.")).ToJsonString());
        if (recorded != source || !JsonNode.DeepEquals(manifest["scheduling"]?["identity"], identity) ||
            manifest["timing_trials"]?.GetValue<int>() != options.TimingTrials ||
            manifest["stat_trials"]?.GetValue<int>() != options.StatTrials)
        {
            throw new InvalidDataException("Historical manifest disagrees with the saved schedule.");
        }

        JsonArray commands = journal.ReadProjection();
        journal.VerifySchedule(publicSha);
        if (await DigestAsync(Record(run, "schedule.json"), ct) != publicSha ||
            commands.OfType<JsonObject>().Any(command =>
                command["label"]?.GetValue<string>() is { } label &&
                (label.StartsWith("time-", StringComparison.Ordinal) ||
                 label.StartsWith("stat-", StringComparison.Ordinal)) &&
                command["timeout_seconds"]?.GetValue<int>() != HistoricalSchedule.MeasurementTimeoutSeconds))
        {
            throw new InvalidDataException("Historical schedule bytes or committed measurement timeout changed.");
        }

        HistoricalScheduleEvidence typed = HistoricalSchedule.ToNative(schedule, options, source, cpus, publicSha);
        HistoricalSchedule.VerifyNative(typed, options, source, cpus, commands);
        return typed;
    }

    private static async Task<JsonObject> ReadObjectAsync(string root, string name, CancellationToken ct) =>
        JsonNode.Parse(await File.ReadAllTextAsync(Record(root, name), ct))?.AsObject()
        ?? throw new InvalidDataException("Invalid historical capture record: " + name);

    private static async Task VerifyBackupAsync(string run, string backup, byte[] plan, CancellationToken ct)
    {
        byte[] archived = await InspectAsync(run, backup, ct);
        if (!plan.AsSpan().SequenceEqual(archived))
        {
            throw new InvalidDataException("Historical schedule backup differs from the approved original.");
        }
    }

    private static async Task<byte[]> InspectAsync(string run, string root, CancellationToken ct)
    {
        using MemoryStream payload = new();
        using (BinaryWriter writer = new(payload, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("cmwf-historical-schedule-migration-v1");
            writer.Write(run);
            foreach (string name in Records(root))
            {
                writer.Write(name);
                writer.Write(await DigestAsync(Record(root, name), ct));
            }
        }

        return payload.ToArray();
    }

    private static string[] Records(string root) =>
        File.Exists(Record(root, Completion)) ? [.. Required, Completion] : Required;

    private static async Task<string> DigestAsync(string path, CancellationToken ct)
    {
        await using FileStream file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
    }

    private static async Task BackupAsync(string run, string backup, CancellationToken ct)
    {
        string stage = backup + "." + Guid.NewGuid().ToString("N");
        _ = Directory.CreateDirectory(stage);
        try
        {
            foreach (string name in Records(run))
            {
                string output = Path.Combine(stage, name);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                await ArtifactStoreFiles.CopyAsync(Record(run, name), output, ct);
            }

            DurableByteWriter.SyncDeploymentDirectory(Path.Combine(stage, "commands.native"));
            DurableByteWriter.SyncDeploymentDirectory(stage);
            Directory.Move(stage, backup);
            DurableByteWriter.SyncDeploymentDirectory(Path.GetDirectoryName(backup)!);
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                Directory.Delete(stage, recursive: true);
            }
        }
    }

    private static async Task PublishAsync(string path, byte[] bytes, CancellationToken ct)
    {
        string stage = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await DurableByteWriter.WriteAsync(stage, bytes, ct);
            DurableByteWriter.PublishNewFile(stage, path);
        }
        finally
        {
            File.Delete(stage);
            File.Delete(stage + ".tmp");
        }
    }

    private static FileStream Lock(string run) =>
        File.Open(Record(run, ".historical-capture.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static string External(string run, string path)
    {
        string absolute = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(run, absolute);
        return relative.Split(Path.DirectorySeparatorChar)[0] == ".." || Path.IsPathFullyQualified(relative)
            ? Record(Path.GetDirectoryName(absolute)!, Path.GetFileName(absolute))
            : throw new ArgumentException("Historical schedule migration outputs must be outside the run directory.");
    }

    private static string Record(string root, string name)
    {
        string result = Path.Combine(root, name);
        ArtifactStoreFiles.RequireUnredirected(root);
        ArtifactStoreFiles.RequireUnredirected(Path.GetDirectoryName(result)!);
        ArtifactStoreFiles.RequireUnredirected(result);
        return result;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}