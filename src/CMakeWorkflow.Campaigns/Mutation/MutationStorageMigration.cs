using System.Globalization;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Campaigns.WeakMemory;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.Mutation;

// Offline, digest-approved conversion of v2 mutation and weak-memory evidence.
// The historical journal is never rewritten. v1 lacks an admitted definition and
// remains a compatibility read path, not an input for this migration.
internal static class MutationStorageMigration
{
    private const int MaximumBytes = 16 * 1024 * 1024;
    private const string Protocol = "cmwf-mutation-storage-v1";
    private const string ArchivedTerminal = "terminal.capnp";
    private const string ArchivedReport = "report.json";

    private sealed record FileIdentity(string Name, long Length, string Sha256);

    private sealed record Source(
        byte[] Marker,
        byte[] Report,
        CampaignTerminalEvidence Terminal,
        EncodedDocument Definition,
        EncodedDocument Result,
        IReadOnlyList<FileIdentity> Files)
    {
        internal byte[] Plan(string run)
        {
            using MemoryStream bytes = new();
            using (BinaryWriter writer = new(bytes, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(Terminal.Campaign == "weak-memory" ? "cmwf-weak-memory-storage-v1" : Protocol);
                writer.Write(run);
                writer.Write(MutationNativeRun.Hash(Marker));
                writer.Write(MutationNativeRun.Hash(Report));
                writer.Write(MutationNativeRun.Hash(Definition.Bytes));
                writer.Write(MutationNativeRun.Hash(Result.Bytes));
                writer.Write(Files.Count);
                foreach (FileIdentity file in Files)
                {
                    writer.Write(file.Name);
                    writer.Write(file.Length);
                    writer.Write(file.Sha256);
                }
            }

            return bytes.ToArray();
        }
    }

    internal static Task<string> PlanAsync(string run, string path, CancellationToken ct) =>
        PlanAsync(run, path, "mutation", ct);

    internal static async Task<string> PlanAsync(string run, string path, string campaign, CancellationToken ct)
    {
        run = Path.TrimEndingDirectorySeparator(Path.GetFullPath(run));
        path = External(run, path);
        using FileStream lease = OpenLease(run);
        Source source = await ReadSourceAsync(run, null, campaign, ct);
        byte[] plan = source.Plan(run);
        string stage = Guard(path + "." + Guid.NewGuid().ToString("N"));
        try
        {
            await DurableByteWriter.WriteAsync(stage, plan, ct);
            DurableByteWriter.PublishNewFile(stage, path);
        }
        finally
        {
            File.Delete(stage);
            File.Delete(stage + ".tmp");
        }

        return MutationNativeRun.Hash(plan);
    }

    internal static Task ApplyAsync(string run, string planPath, string digest, string backup,
        Func<string, Task> fault, CancellationToken ct) =>
        ApplyAsync(run, planPath, digest, backup, "mutation", fault, ct);

    internal static async Task ApplyAsync(string run, string planPath, string digest, string backup,
        string campaign, Func<string, Task> fault, CancellationToken ct)
    {
        run = Path.TrimEndingDirectorySeparator(Path.GetFullPath(run));
        planPath = External(run, planPath);
        backup = External(run, backup);
        byte[] plan = await ReadBoundedAsync(planPath, ct);
        if (!string.Equals(MutationNativeRun.Hash(plan), digest, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Mutation migration approval differs from the plan.");
        }

        using FileStream lease = OpenLease(run);
        string markerPath = Marker(run);
        CampaignTerminalEvidence current = CampaignTerminalEvidence.Decode(await ReadBoundedAsync(markerPath, ct));
        if (current.Campaign != campaign)
        {
            throw new InvalidDataException("Campaign migration command does not match the retained campaign.");
        }

        if (current.ResultDocumentId is not null)
        {
            Source archived = await ReadSourceAsync(run, backup, campaign, ct);
            RequirePlan(run, archived, plan);
            CampaignTerminalEvidence expected = ExpectedTerminal(archived);
            if (!current.Encode().AsSpan().SequenceEqual(expected.Encode()))
            {
                throw new InvalidDataException("Mutation migration receipt differs from the approved original.");
            }
        }
        else
        {
            Source source = await ReadSourceAsync(run, null, campaign, ct);
            RequirePlan(run, source, plan);
            if (!Directory.Exists(backup))
            {
                await BackupAsync(run, backup, source, ct);
            }

            Source archived = await ReadSourceAsync(run, backup, campaign, ct);
            RequirePlan(run, archived, plan);
            string trial = source.Terminal.TrialJournal!;
            string store = CampaignEvidenceDocuments.TrialStorePath(run, trial);
            DocumentDescriptor definition = await CampaignEvidenceDocuments.PublishAsync(store, source.Definition.Bytes,
                source.Definition.Descriptor.Codec, "definition", null, ct);
            DocumentDescriptor result = await CampaignEvidenceDocuments.PublishAsync(store, source.Result.Bytes,
                source.Result.Descriptor.Codec, "result", null, ct);
            CampaignTerminalEvidence migrated = ExpectedTerminal(source);
            if (definition.Id.Value != migrated.DefinitionDocumentId ||
                definition.Blob.Value != migrated.DefinitionBlobId ||
                result.Id.Value != migrated.ResultDocumentId || result.Blob.Value != migrated.ResultBlobId)
            {
                throw new InvalidDataException("Mutation migration publication differs from the approved documents.");
            }

            await fault(campaign + "-migration-before-commit");
            _ = Guard(markerPath + ".tmp");
            await DurableByteWriter.WriteAsync(markerPath, migrated.Encode(), ct);
            await fault(campaign + "-migration-after-commit");
        }

        CampaignTerminalEvidence reopened = CampaignTerminalEvidence.Decode(await ReadBoundedAsync(markerPath, ct));
        await CampaignTrialEvidence.VerifyAsync(run, reopened, null, ct);
        if (reopened.Campaign == "weak-memory")
        {
            _ = await WeakMemoryNativeDocuments.ReadAsync(run, reopened, null, ct);
        }
        else if (reopened.IsQueueMutation)
        {
            _ = await QueueMutationNativeDocuments.ReadAsync(run, reopened, null, ct);
        }
        else
        {
            _ = await MutationNativeDocuments.ReadAsync(run, reopened, null, ct);
        }
    }

    private static CampaignTerminalEvidence ExpectedTerminal(Source source)
    {
        DocumentDescriptor definition = source.Definition.Descriptor;
        DocumentDescriptor result = source.Result.Descriptor;
        return source.Terminal with
        {
            DefinitionDocumentId = definition.Id.Value,
            DefinitionBlobId = definition.Blob.Value,
            ResultDocumentId = result.Id.Value,
            ResultBlobId = result.Blob.Value,
            IsQueueMutation = definition.Codec == DocumentCodec.QueueMutationDefinitionCapnp,
            HistoricalTerminalSha256 = MutationNativeRun.Hash(source.Marker)
        };
    }

    private static void RequirePlan(string run, Source source, byte[] plan)
    {
        if (!plan.AsSpan().SequenceEqual(source.Plan(run)))
        {
            throw new InvalidDataException("Mutation source or backup differs from approved plan.");
        }
    }

    private static async Task<Source> ReadSourceAsync(string run, string? backup, string campaign, CancellationToken ct)
    {
        byte[] marker =
            await ReadBoundedAsync(backup is null ? Marker(run) : Guard(Path.Combine(backup, ArchivedTerminal)), ct);
        CampaignTerminalEvidence terminal = CampaignTerminalEvidence.Decode(marker);
        if (terminal.Campaign != campaign || terminal.ResultDocumentId is not null ||
            terminal.TrialJournal is not { } trial ||
            !Guid.TryParseExact(trial, "N", out Guid id) || id == Guid.Empty)
        {
            throw new InvalidDataException("Migration requires a v2 campaign terminal and its original trial journal.");
        }

        string trialRoot = Guard(Path.Combine(run, CampaignTerminalEvidence.DirectoryName, trial));
        await CampaignTrialEvidence.VerifyAsync(run, terminal, null, ct);
        Dictionary<string, string?> options = new OrderedCommandJournal(trialRoot).ReadLegacyCampaignDefinition();
        if (options.Count != (campaign == "weak-memory" ? 8 : 9) || options.GetValueOrDefault("campaign") != campaign ||
            options.GetValueOrDefault("report") != terminal.Report)
        {
            throw new InvalidDataException("Unexpected historical mutation admission fields.");
        }

        byte[] report =
            await ReadBoundedAsync(
                Guard(backup is null ? Path.Combine(run, terminal.Report) : Path.Combine(backup, ArchivedReport)), ct);
        if (MutationNativeRun.Hash(report) != terminal.ReportSha256)
        {
            throw new InvalidDataException("Historical mutation report differs from terminal digest.");
        }

        (EncodedDocument definition, EncodedDocument result) = campaign == "weak-memory"
            ? WeakMemoryHistoricalReport.Convert(options, terminal, trial, report)
            : Required(options, "suite") == "queue"
                ? ConvertQueue(options, terminal, trial, report)
                : ConvertProtocol(options, terminal, trial, report);
        List<FileIdentity> files = await SnapshotAsync(trialRoot, ct);
        return backup is not null && !files.SequenceEqual(await SnapshotAsync(Guard(Path.Combine(backup, "trial")), ct))
            ? throw new InvalidDataException("Mutation backup journal or logs differ from the original.")
            : new(marker, report, terminal, definition, result, files);
    }

    private static (EncodedDocument Definition, EncodedDocument Result) ConvertProtocol(
        Dictionary<string, string?> options,
        CampaignTerminalEvidence terminal, string trial, byte[] report)
    {
        MutationDefinitionEvidence definition = new(Required(options, "source"), Required(options, "suite"),
            Required(options, "compiler"), Required(options, "seed"), Integer(options, "cases"),
            Integer(options, "steps"),
            Integer(options, "timeoutSeconds"), null);
        EncodedDocument admitted =
            WorkflowDocuments.ImportCampaignEvidence(definition.Encode(), DocumentCodec.MutationDefinitionCapnp);
        MutationObservations observed = ParseReport(report, definition);
        MutationResultEvidence result = new(trial, admitted.Descriptor.Id.Value, terminal.Status, terminal.ReportSha256,
            observed.Baseline, observed.Mutants);
        return (admitted, WorkflowDocuments.ImportCampaignEvidence(result.Encode(), DocumentCodec.MutationResultCapnp));
    }

    private static (EncodedDocument Definition, EncodedDocument Result) ConvertQueue(
        Dictionary<string, string?> options,
        CampaignTerminalEvidence terminal, string trial, byte[] report)
    {
        QueueMutationDefinitionEvidence definition = new(Required(options, "source"), Required(options, "compiler"),
            Required(options, "seed"), Integer(options, "cases"), Integer(options, "steps"),
            Integer(options, "timeoutSeconds"), null, null);
        EncodedDocument admitted =
            WorkflowDocuments.ImportCampaignEvidence(definition.Encode(), DocumentCodec.QueueMutationDefinitionCapnp);
        using JsonDocument document = JsonDocument.Parse(report);
        JsonElement root = document.RootElement;
        RequireFields(root, ["compiler", "seed", "cases", "steps", "results"]);
        if (Text(root, "compiler") != definition.Compiler || Text(root, "seed") != definition.Seed ||
            !root.GetProperty("cases").TryGetInt32(out int cases) || cases != definition.Cases ||
            !root.GetProperty("steps").TryGetInt32(out int steps) || steps != definition.Steps)
        {
            throw new InvalidDataException("Historical queue mutation report differs from admitted options.");
        }

        List<QueueMutationObservationEvidence> observed = [];
        foreach (JsonProperty property in root.GetProperty("results").EnumerateObject())
        {
            JsonElement value = property.Value;
            RequireFields(value, ["status", "output"]);
            observed.Add(new(property.Name, Text(value, "status"), Text(value, "output")));
        }

        // Historical report did not attribute compiler failures to variants. Never invent them.
        QueueMutationResultEvidence result = new(trial, admitted.Descriptor.Id.Value, terminal.Status,
            terminal.ReportSha256,
            observed, null);
        return (admitted,
            WorkflowDocuments.ImportCampaignEvidence(result.Encode(), DocumentCodec.QueueMutationResultCapnp));
    }

    private static string Required(Dictionary<string, string?> options, string key) =>
        options.GetValueOrDefault(key) ?? throw new InvalidDataException("Missing historical mutation option: " + key);

    private static int Integer(Dictionary<string, string?> options, string key) =>
        int.TryParse(Required(options, key), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            ? value
            : throw new InvalidDataException("Invalid historical mutation integer: " + key);

    private static MutationObservations ParseReport(byte[] report, MutationDefinitionEvidence definition)
    {
        using JsonDocument document = JsonDocument.Parse(report);
        JsonElement root = document.RootElement;
        RequireFields(root, ["compiler", "seed", "cases", "steps", "baseline", "mutants"]);
        if (Text(root, "compiler") != definition.Compiler || Text(root, "seed") != definition.Seed ||
            !root.GetProperty("cases").TryGetInt32(out int cases) || cases != definition.Cases ||
            !root.GetProperty("steps").TryGetInt32(out int steps) || steps != definition.Steps)
        {
            throw new InvalidDataException("Historical mutation report differs from admitted options.");
        }

        MutationObservations observed = new();
        foreach (JsonProperty property in root.GetProperty("baseline").EnumerateObject())
        {
            JsonElement value = property.Value;
            RequireFields(value, ["status", "output"]);
            observed.Baseline.Add(new(property.Name, Text(value, "status"), Text(value, "output")));
        }

        foreach (JsonProperty property in root.GetProperty("mutants").EnumerateObject())
        {
            JsonElement value = property.Value;
            RequireFields(value, ["status", "model", "source", "seconds", "output"]);
            if (!value.GetProperty("seconds").TryGetDouble(out double seconds) || !double.IsFinite(seconds))
            {
                throw new InvalidDataException("Invalid historical mutation duration.");
            }

            observed.Mutants.Add(new(property.Name, Text(value, "model"), Text(value, "source"), Text(value, "status"),
                seconds, Text(value, "output")));
        }

        return observed;
    }

    private static string Text(JsonElement value, string name) => value.GetProperty(name).GetString()
                                                                  ?? throw new InvalidDataException(
                                                                      "Missing historical mutation text: " + name);

    private static void RequireFields(JsonElement value, ReadOnlySpan<string> expected)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (JsonProperty field in value.EnumerateObject())
        {
            if (!names.Add(field.Name) || !expected.Contains(field.Name))
            {
                throw new InvalidDataException("Unexpected or duplicate historical mutation field: " + field.Name);
            }
        }

        if (names.Count != expected.Length)
        {
            throw new InvalidDataException("Incomplete historical mutation object.");
        }
    }

    private static async Task<List<FileIdentity>> SnapshotAsync(string trial, CancellationToken ct)
    {
        string journal = Guard(Path.Combine(trial, OrderedCommandJournal.NamespaceName, "journal.sqlite"));
        foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
        {
            if (File.Exists(Guard(journal + suffix)))
            {
                throw new InvalidDataException("Stop and quiesce the historical journal before migration.");
            }
        }

        string logs = Guard(Path.Combine(trial, "logs"));
        if (Directory.EnumerateDirectories(logs).Any())
        {
            throw new InvalidDataException("Unexpected nested mutation log directory.");
        }

        List<FileIdentity> files = [];
        foreach (string path in Directory.EnumerateFiles(logs).Append(journal).Order(StringComparer.Ordinal))
        {
            string file = Guard(path);
            files.Add(new(Path.GetRelativePath(trial, file).Replace(Path.DirectorySeparatorChar, '/'),
                new FileInfo(file).Length, await Core.CommandExecution.Sha256Async(file, ct)));
        }

        return files;
    }

    private static async Task BackupAsync(string run, string backup, Source source, CancellationToken ct)
    {
        string stage = Guard(backup + "." + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(stage);
        try
        {
            string trial =
                Guard(Path.Combine(run, CampaignTerminalEvidence.DirectoryName, source.Terminal.TrialJournal!));
            await DurableByteWriter.WriteAsync(Path.Combine(stage, ArchivedTerminal), source.Marker, ct);
            await DurableByteWriter.WriteAsync(Path.Combine(stage, ArchivedReport), source.Report, ct);
            foreach (FileIdentity file in source.Files)
            {
                string target = Guard(Path.Combine(stage, "trial", file.Name));
                string parent = Path.GetDirectoryName(target)!;
                _ = Directory.CreateDirectory(parent);
                await CopyAsync(Guard(Path.Combine(trial, file.Name)), target, ct);
                if (new FileInfo(target).Length != file.Length ||
                    await Core.CommandExecution.Sha256Async(target, ct) != file.Sha256)
                {
                    throw new InvalidDataException("Mutation backup file changed while copying.");
                }

                DurableByteWriter.SyncDeploymentDirectory(parent);
            }

            DurableByteWriter.SyncDeploymentDirectory(Path.Combine(stage, "trial"));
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

    private static async Task CopyAsync(string source, string destination, CancellationToken ct)
    {
        await using FileStream input = File.OpenRead(source);
        await using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output, ct);
        await output.FlushAsync(ct);
        DurableByteWriter.SyncDeploymentFile(output);
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, CancellationToken ct)
    {
        using FileStream stream = File.OpenRead(path);
        if (stream.Length is < 1 or > MaximumBytes)
        {
            throw new InvalidDataException("Invalid mutation migration input size.");
        }

        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    private static string Marker(string run) => Guard(Path.Combine(run, CampaignTerminalEvidence.DirectoryName,
        CampaignTerminalEvidence.FileName));

    private static FileStream OpenLease(string run) => File.Open(
        Guard(Path.Combine(run, CampaignTerminalEvidence.DirectoryName, ".lock")),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static string External(string run, string path)
    {
        string absolute = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(run, absolute);
        return relative.Split(Path.DirectorySeparatorChar)[0] == ".." || Path.IsPathFullyQualified(relative)
            ? Guard(absolute)
            : throw new ArgumentException("Mutation migration plan and backup must be outside the run directory.");
    }

    private static string Guard(string path)
    {
        for (string? item = path; item is not null; item = Path.GetDirectoryName(item))
        {
            ArtifactStoreFiles.RequireUnredirected(item);
        }

        return path;
    }
}