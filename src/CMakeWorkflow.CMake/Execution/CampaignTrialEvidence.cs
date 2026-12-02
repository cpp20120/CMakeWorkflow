using System.Diagnostics;
using System.Globalization;
using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.CMake.Execution;

// One connection/request owns dispatch. A completed nonzero exit is an observed
// trial outcome, not permission to repeat an uncertain command. No resume API.
internal sealed class CampaignTrialEvidence(string directory, string id, string definitionDigest, Action<string>? pathGuard)
{
    private readonly OrderedCommandJournal journal = new(directory);
    private int count;

    internal static CampaignTrialEvidence Begin(string output, string campaign, string report,
        IReadOnlyDictionary<string, string?> options, Action<string>? guard = null, Guid? trialId = null)
    {
        // A caller may reserve the ID before publishing its typed definition.
        // The journal still refuses to initialize an existing command namespace.
        if (trialId == Guid.Empty)
        {
            throw new ArgumentException("Campaign trial identity cannot be empty.", nameof(trialId));
        }

        string root = Path.Combine(output, CampaignTerminalEvidence.DirectoryName);
        string id = (trialId ?? Guid.NewGuid()).ToString("N");
        string directory = Path.Combine(root, id);
        foreach (string path in new[] { root, directory, Path.Combine(directory, "logs"),
                     Path.Combine(directory, OrderedCommandJournal.NamespaceName) })
        {
            Require(path, guard);
        }
        Dictionary<string, string?> definition = new(options, StringComparer.Ordinal)
        {
            ["campaign"] = campaign,
            ["report"] = Path.GetFileName(report)
        };
        _ = Directory.CreateDirectory(Path.Combine(directory, "logs"));
        CampaignTrialEvidence evidence = new(directory, id, OrderedCommandJournal.HashFields(definition), guard);
        evidence.journal.Initialize(definition);
        DurableByteWriter.SyncDeploymentDirectory(root);
        DurableByteWriter.SyncDeploymentDirectory(output);
        return evidence;
    }

    internal async Task<CommandResult> RunAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string label = "trial-" + (count + 1).ToString("D8", CultureInfo.InvariantCulture);
        string[] argv = [.. arguments];
        string? executableSha = Path.IsPathFullyQualified(executable) && File.Exists(executable)
            ? await CommandExecution.Sha256Async(executable, ct) : null;
        OrderedCommandJournal.Intent intent = new(label, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            [executable, .. argv], Path.GetFullPath(workingDirectory), checked((int)Math.Ceiling(timeout.TotalSeconds)),
            null, OrderedCommandJournal.HashFields(environment ?? new Dictionary<string, string?>()), true, executableSha);
        journal.Append(intent, count, definitionDigest);
        count++;
        Stopwatch timer = Stopwatch.StartNew();
        CommandResult result = await CommandExecution.RunAsync(executable, argv, workingDirectory, timeout, environment, ct);
        timer.Stop();
        string stdout = result.Stdout ?? result.Output;
        string stderr = result.Stderr ?? "";
        await WriteLogAsync(label, ".stdout", stdout);
        await WriteLogAsync(label, ".stderr", stderr);
        journal.Complete(intent, new(result.ExitCode, result.TimedOut, timer.Elapsed.TotalSeconds,
            OrderedCommandJournal.Hash(stdout), OrderedCommandJournal.Hash(stderr)), count, definitionDigest);
        return result;
    }

    private Task WriteLogAsync(string label, string suffix, string text)
    {
        string path = Path.Combine(directory, "logs", label + suffix);
        Require(path, pathGuard);
        Require(path + ".tmp", pathGuard);
        return DurableByteWriter.WriteAsync(path, Encoding.UTF8.GetBytes(text), CancellationToken.None);
    }

    internal async Task<CampaignTerminalEvidence> SealAsync(CampaignTerminalEvidence terminal)
    {
        string digest = await ReadDigestAsync(directory, terminal, pathGuard, CancellationToken.None);
        return terminal with { TrialJournal = id, TrialEvidenceSha256 = digest };
    }

    internal static async Task VerifyAsync(string output, CampaignTerminalEvidence terminal, Action<string>? guard, CancellationToken ct)
    {
        if (terminal.TrialJournal is not { } trial)
        {
            return; // Historical native version-one completion.
        }
        string root = Path.Combine(output, CampaignTerminalEvidence.DirectoryName);
        Require(root, guard);
        string directory = Path.Combine(root, trial);
        // A migrated mutation result retains the original journal and exact terminal
        // identity. Never pretend that the old journal admitted new document IDs.
        CampaignTerminalEvidence journalTerminal = terminal;
        if (terminal.Campaign is "mutation" or "weak-memory" && terminal.HistoricalTerminalSha256 is { } original)
        {
            journalTerminal = terminal with
            {
                DefinitionDocumentId = null,
                DefinitionBlobId = null,
                ResultDocumentId = null,
                ResultBlobId = null,
                HistoricalTerminalSha256 = null,
                IsQueueMutation = false
            };
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(journalTerminal.Encode())) != original)
            {
                throw new InvalidDataException("Migrated mutation terminal differs from its original identity.");
            }
        }
        if (await ReadDigestAsync(directory, journalTerminal, guard, ct) != terminal.TrialEvidenceSha256)
        {
            throw new InvalidDataException("Campaign trial evidence differs from terminal completion.");
        }
    }

    private static async Task<string> ReadDigestAsync(string directory, CampaignTerminalEvidence terminal,
        Action<string>? guard, CancellationToken ct)
    {
        Require(directory, guard);
        string logs = Path.Combine(directory, "logs");
        Require(logs, guard);
        (string digest, IReadOnlyList<OrderedCommandJournal.Entry> commands) = new OrderedCommandJournal(directory).ReadCampaign(terminal.Campaign,
            terminal.Report, terminal.Status == "succeeded", terminal.DefinitionDocumentId, terminal.DefinitionBlobId, guard);
        for (int i = 0; i < commands.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            OrderedCommandJournal.Entry entry = commands[i];
            string label = "trial-" + (i + 1).ToString("D8", CultureInfo.InvariantCulture);
            if (entry.Intent.Label != label)
            {
                throw new InvalidDataException("Campaign trial identity changed.");
            }
            if (entry.Outcome is not { ReturnCode: not null } observed)
            {
                continue; // Interrupted final intent remains unknown, never retried implicitly.
            }
            foreach ((string suffix, string? expected) in new[] { (".stdout", observed.StdoutSha256), (".stderr", observed.StderrSha256) })
            {
                string path = Path.Combine(logs, label + suffix);
                Require(path, guard);
                if (await CommandExecution.Sha256Async(path, ct) != expected)
                {
                    throw new InvalidDataException("Campaign trial output digest changed.");
                }
            }
        }
        return digest;
    }

    private static void Require(string path, Action<string>? guard)
    {
        guard?.Invoke(path);
        ArtifactStoreFiles.RequireUnredirected(path);
    }
}
