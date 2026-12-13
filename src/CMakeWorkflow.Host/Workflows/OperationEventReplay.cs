using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Persistence;
using System.Text.Json;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Serialization;

namespace CMakeWorkflow.Host.Workflows;

/// <summary>Reads operation audit/progress journals; events never authorize recovery dispatch.</summary>
public static class OperationEventReplay
{
    // Events are an audit/progress feed, never a recovery checkpoint.
    internal static async Task<OperationEventsPage> ReadAsync(WorkspaceReadPaths paths,
        OperationEventsRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.OperationId) || request.OperationId.Length > 128 ||
            request.AfterSequence < 0 || request.Limit is < 1 or > 500)
        {
            throw new ArgumentException("Invalid event cursor or page limit.");
        }

        string db = WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory);
        _ = paths.Require(db);
        if (!File.Exists(db))
        {
            throw new KeyNotFoundException("Unknown operation.");
        }

        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        DurableAcceptanceStore.RecoveryInspection inspection = store.InspectRecovery(request.OperationId);
        if (store.UsesNativeWorkflowEvents && (store.ReadBinaryInput(request.OperationId) is not null ||
                                               (store.UsesNativeProcessCheckpoints &&
                                                store.GetDomainKind(request.OperationId) == "process")))
        {
            return await store.ReadWorkflowEventsAsync(request, ct);
        }

        if (inspection.RunDirectory is null)
        {
            return new(request.OperationId, request.AfterSequence, request.AfterSequence, false, []);
        }

        string journalPath = paths.Require(Path.Combine(inspection.RunDirectory, "events.jsonl"));
        return !File.Exists(journalPath)
            ? new(request.OperationId, request.AfterSequence, request.AfterSequence, false, [])
            : new FileInfo(journalPath).Length > 32 * 1024 * 1024
                ? throw new InvalidDataException("Event journal exceeds the 32 MiB read limit.")
                : await ReadJournalAsync(journalPath, request.OperationId, request.AfterSequence, request.Limit, ct);
    }

    /// <summary>Reads increasing sequences after an exclusive cursor without mutating the journal.</summary>
    /// <remarks>
    /// Ignores an interrupted malformed final append; rejects malformed interior entries and non-monotonic sequences.
    /// Limit is 1..500 and the cursor is nonnegative. An empty page does not establish completion.
    /// </remarks>
    public static async Task<OperationEventsPage> ReadJournalAsync(string journalPath, string operationId,
        long afterSequence, int limit, CancellationToken ct)
    {
        if (afterSequence < 0 || limit is < 1 or > 500)
        {
            throw new ArgumentException("Invalid cursor or limit.");
        }

        List<WorkflowEvent> items = [];
        long previous = 0;
        using FileStream file = new(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new(file);
        string? nextLine = await reader.ReadLineAsync(ct);
        while (nextLine is not null)
        {
            string line = nextLine;
            nextLine = await reader.ReadLineAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (line.Length > 1024 * 1024)
            {
                throw new InvalidDataException("Oversized journal entry.");
            }

            WorkflowEvent? entry;
            try
            {
                entry = JsonSerializer.Deserialize(line, WorkflowProtocolJson.Default.WorkflowEvent);
            }
            catch (JsonException) when (nextLine is null)
            {
                break;
            } // interrupted final append

            if (entry is null || entry.Sequence <= previous)
            {
                throw new InvalidDataException("Invalid or non-monotonic event sequence.");
            }

            previous = entry.Sequence;
            if (entry.Sequence <= afterSequence)
            {
                continue;
            }

            if (items.Count == limit)
            {
                return new(operationId, afterSequence, items[^1].Sequence, true, items);
            }

            items.Add(entry);
        }

        return new(operationId, afterSequence,
            items.Count == 0 ? afterSequence : items[^1].Sequence, false, items);
    }
}