using System.Diagnostics;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Core;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.CMake.Execution;

public sealed partial class WorkflowCommandDispatcher
{
    internal sealed class Historical
    {
        private readonly WorkflowCommandDispatcher owner;
        private readonly OrderedCommandJournal journal;
        private readonly IReadOnlyList<OrderedCommandJournal.Entry> saved;
        private int cursor;
        private string? tailDigest;

        internal Historical(string output, IReadOnlyDictionary<string, string> environment,
            Action<WorkflowDispatchEvent> observer)
        {
            owner = new(output, environment, observer);
            journal = new(owner.output, historicalAuthority: true);
            saved = journal.ReadHistoricalDispatch();
            if (saved.FirstOrDefault(entry => entry.Outcome is not { ReturnCode: 0, TimedOut: false }) is { } stopped)
            {
                string reason = stopped.RecoveryState == CampaignRecoveryState.UnknownExternalOutcome
                    ? "the external outcome is unknown"
                    : "the command already completed unsuccessfully";
                throw new InvalidDataException(
                    $"Cannot resume '{stopped.Intent.Label}': {reason}. Preserve the run for reconciliation.");
            }

            tailDigest = saved.Count == 0 ? null : saved[^1].Digest();
        }

        internal IEnumerable<OrderedCommandJournal.Entry> SavedMeasurements => saved.Where(entry =>
            entry.Intent.Label.StartsWith("time-", StringComparison.Ordinal) ||
            entry.Intent.Label.StartsWith("stat-", StringComparison.Ordinal));

        internal async Task<OrderedCommandJournal.Entry> RunAsync(string label, string executable, string[] arguments,
            string? declaredOutput, int timeout, string? executableSha256, bool allowDispatch, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            OrderedCommandJournal.Intent intent = OrderedCommandJournal.Prepare(label, executable, arguments,
                owner.output,
                timeout, declaredOutput, owner.environment, captureLogs: true, executableSha256);
            if (cursor < saved.Count)
            {
                OrderedCommandJournal.Entry retained = saved[cursor++];
                OrderedCommandJournal.Intent previous = retained.Intent;
                return previous == (intent with { Argv = previous.Argv, StartedUtc = previous.StartedUtc }) &&
                       previous.Argv.SequenceEqual(intent.Argv, StringComparer.Ordinal)
                    ? retained
                    : throw new InvalidDataException(
                        $"Cannot resume '{label}': committed historical command identity or order changed.");
            }

            if (!allowDispatch)
            {
                throw new InvalidDataException(
                    $"Retained observation '{label}' is missing its committed command. Preserve the run for reconciliation.");
            }

            // The only writer holds the historical capture lease. Validate the
            // indexed tail in the same transaction that commits the next intent.
            journal.AppendHistorical(intent, cursor, tailDigest);
            cursor++;
            owner.Notify(new WorkflowDispatchEvent("started", label, TimeSpan.Zero));
            Stopwatch elapsed = Stopwatch.StartNew();
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            OrderedCommandJournal.Outcome outcome = new(null, null, 0);
            try
            {
                (int code, NodeResult result) =
                    await owner.RunProcessAsync(label, executable, arguments, deadline.Token);
                string stdout = await CommandExecution.Sha256Async(LogPath(label, ".stdout"), ct);
                string stderr = await CommandExecution.Sha256Async(LogPath(label, ".stderr"), ct);
                string? generated = code == 0 && declaredOutput is not null
                    ? await CommandExecution.Sha256Async(declaredOutput, ct)
                    : null;
                outcome = new(code, false, 0, stdout, stderr, generated, Resources: result.ProcessResources);
                if (code != 0)
                {
                    string diagnostic = await File.ReadAllTextAsync(LogPath(label, ".stderr"), ct);
                    throw new IOException($"{label} failed ({code}): " +
                                          diagnostic[^Math.Min(3000, diagnostic.Length)..]);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                outcome = outcome with { TimedOut = true };
                throw new IOException($"{label} timed out after {timeout} seconds.");
            }
            finally
            {
                outcome = outcome with { ElapsedSeconds = elapsed.Elapsed.TotalSeconds };
                journal.CompleteHistorical(intent, outcome, cursor);
                owner.Notify(new WorkflowDispatchEvent(
                    outcome is { ReturnCode: 0, TimedOut: false } ? "succeeded" : "stopped",
                    label, elapsed.Elapsed));
            }

            OrderedCommandJournal.Entry committed = new(intent, outcome);
            tailDigest = committed.Digest();
            return committed;
        }

        internal async Task<string> ReadStdoutAsync(OrderedCommandJournal.Entry entry, CancellationToken ct)
        {
            _ = await journal.VerifyHistoricalDispatchAsync(entry, null, 0, ct);
            string stdout = await File.ReadAllTextAsync(LogPath(entry.Intent.Label, ".stdout"), ct);
            NotifyVerifiedReplay(entry);
            return stdout;
        }

        internal async Task<HistoricalNumericalObservation> ReadObservationAsync(OrderedCommandJournal.Entry entry,
            HistoricalScheduleEvidence schedule, int ordinal, CancellationToken ct)
        {
            byte[] raw = await journal.VerifyHistoricalDispatchAsync(entry, schedule, ordinal, ct)
                         ?? throw new InvalidDataException("Historical observation has no committed raw output.");
            HistoricalNumericalObservation observation =
                HistoricalRawNumericalEvidence.ParseObservation(ordinal, schedule, raw);
            NotifyVerifiedReplay(entry);
            return observation;
        }

        internal void RequireEnd()
        {
            if (cursor < saved.Count)
            {
                throw new InvalidDataException(
                    "The historical journal contains unexpected commands after the final capture step.");
            }
        }

        private void NotifyVerifiedReplay(OrderedCommandJournal.Entry entry)
        {
            if (cursor > 0 && cursor <= saved.Count && ReferenceEquals(saved[cursor - 1], entry))
            {
                owner.Notify(new WorkflowDispatchEvent("verified", entry.Intent.Label, TimeSpan.Zero));
            }
        }

        private string LogPath(string label, string suffix) => Path.Combine(owner.output, "logs", label + suffix);
    }

    private WorkflowCommandDispatcher(string output, IReadOnlyDictionary<string, string> environment,
        Action<WorkflowDispatchEvent> observer)
    {
        this.output = Path.GetFullPath(output);
        this.environment = new Dictionary<string, string>(environment, StringComparer.Ordinal);
        this.observer = observer;
        commands = [];
        commandsPath = Path.Combine(this.output, "commands.json");
    }
}