using CMakeWorkflow.Contracts.History;

namespace CMakeWorkflow.Host.Workflows;

internal sealed record OperationGraphEvidence(OperationReference Operation, string? Input, string? Plan,
    string? Report, string? Source, string? Checkpoint, string? HistoryDatabase, IReadOnlyList<IndexedRunIdentity> HistoryRuns);

public sealed partial class DurableAcceptanceStore
{
    internal IEnumerable<OperationGraphEvidence> GraphOperations(CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            OperationListPage page = ListOperations(new(Limit: 100, Cursor: cursor), ct);
            foreach (OperationReference operation in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                string id = operation.OperationId;
                BinaryWorkflowInput? input = operation.Kind == "workflow" ? ReadBinaryInput(id) : null;
                string? plan = input is not null && UsesDocumentPlans ? FindPlanAuthorization(id, null)?.Document.Value : null;
                NativeReportReference? report = ReadNativeReportReference(id);
                HistoryIndexStatus history = GetHistoryIndexStatus(id);
                bool indexed = history.State == HistoryIndexState.Indexed;
                (string RunDirectory, string CheckpointSha256)? checkpoint = GetDispatchCheckpoint(id);
                yield return new(operation, input?.Document.Id.Value, plan, report?.Document.Value, GetSourceSnapshotId(id),
                    checkpoint?.CheckpointSha256, indexed ? history.DatabasePath : null, indexed ? IndexedHistoryRuns(id) : []);
            }
            cursor = page.NextCursor;
        } while (cursor is not null);
    }
}
