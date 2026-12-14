using System.Globalization;
using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.CMake.Execution;

// Verification of retained evidence; no process execution or recovery admission.
internal static class CampaignTrialVerifier
{
    internal static async Task VerifyAsync(string output, CampaignTerminalEvidence terminal, Action<string>? guard,
        CancellationToken ct)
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
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(journalTerminal.Encode())) !=
                original)
            {
                throw new InvalidDataException("Migrated mutation terminal differs from its original identity.");
            }
        }

        if (await ReadDigestAsync(directory, journalTerminal, guard, ct) != terminal.TrialEvidenceSha256)
        {
            throw new InvalidDataException("Campaign trial evidence differs from terminal completion.");
        }
    }

    internal static async Task<string> ReadDigestAsync(string directory, CampaignTerminalEvidence terminal,
        Action<string>? guard, CancellationToken ct)
    {
        Require(directory, guard);
        string logs = Path.Combine(directory, "logs");
        Require(logs, guard);
        (string digest, IReadOnlyList<OrderedCommandJournal.Entry> commands) =
            new OrderedCommandJournal(directory).ReadCampaign(terminal.Campaign,
                terminal.Report, terminal.Status == "succeeded", terminal.DefinitionDocumentId,
                terminal.DefinitionBlobId, guard);
        await VerifyLogsAsync(directory, commands, guard, strict: false, ct);
        return digest;
    }

    internal static async Task VerifyLogsAsync(string directory, IReadOnlyList<OrderedCommandJournal.Entry> commands,
        Action<string>? guard, bool strict, CancellationToken ct)
    {
        for (int i = 0; i < commands.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            OrderedCommandJournal.Entry entry = commands[i];
            string label = Label(i);
            if (entry.Intent.Label != label)
            {
                throw new InvalidDataException("Campaign trial identity changed.");
            }

            if (entry.Outcome is null)
            {
                continue; // Interrupted final intent remains unknown, never retried implicitly.
            }

            if (entry.Outcome is not { ReturnCode: not null } observed)
            {
                if (strict)
                {
                    throw new InvalidDataException($"Campaign outcome '{label}' has no observed exit.");
                }

                continue;
            }

            if (strict && (observed.TimedOut is null || !double.IsFinite(observed.ElapsedSeconds) ||
                           observed.ElapsedSeconds < 0))
            {
                throw new InvalidDataException($"Campaign outcome '{label}' has invalid observation fields.");
            }

            _ = await ReadLogAsync(directory, label, ".stdout", observed.StdoutSha256, guard, ct);
            _ = await ReadLogAsync(directory, label, ".stderr", observed.StderrSha256, guard, ct);
        }
    }

    internal static string Label(int index) => "trial-" + (index + 1).ToString("D8", CultureInfo.InvariantCulture);

    internal static async Task<string> ReadLogAsync(string directory, string label, string suffix, string? expected,
        Action<string>? guard, CancellationToken ct)
    {
        string path = Path.Combine(directory, "logs", label + suffix);
        Require(path, guard);
        byte[] bytes = await File.ReadAllBytesAsync(path, ct);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) == expected
            ? Encoding.UTF8.GetString(bytes)
            : throw new InvalidDataException($"Campaign trial output digest changed: {label}{suffix}");
    }

    internal static void Require(string path, Action<string>? guard)
    {
        guard?.Invoke(path);
        ArtifactStoreFiles.RequireUnredirected(path);
    }
}