using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.CMake.Planning;

namespace CMakeWorkflow.Host.History;

internal static class HistoryDatabaseAuthorization
{
    private static readonly string[] SidecarSuffixes = ["-journal", "-wal", "-shm"];

    internal static string AuthorizeDatabase(WorkspaceReadPaths paths, string database)
    {
        string resolved = paths.DatabaseForWrite(database);
        string ledger = paths.Require(WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory));
        return WorkflowPlanner.PathComparer.Equals(resolved, ledger) ||
               SidecarSuffixes.Any(suffix => WorkflowPlanner.PathComparer.Equals(resolved, ledger + suffix)) ||
               WorkflowLedgerPath.InBinaryMetadata(paths.WorkspaceDirectory, resolved)
            ? throw new ApplicationRefusal("invalid_history_policy",
                "History cannot use the operation ledger or execution document store.")
            : resolved;
    }
}