using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Host.Workflows;

internal static class BinaryWorkflowAdmission
{
    /// <summary>Fences a fresh operation ledger namespace before enabling binary admission.</summary>
    internal static void InitializeWorkspace(string workspace)
    {
        if (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace))
        {
            throw new ArgumentException("An existing absolute workspace directory is required.", nameof(workspace));
        }

        string canonical = new WorkspaceReadPaths(workspace).WorkspaceDirectory;
        using FileStream lease = WorkspaceDeploymentLease.Open(canonical, exclusive: false);
        WorkflowLedgerPath.Fence(canonical);
        using DurableAcceptanceStore ledger = new(canonical);
    }

    internal static async Task<DocumentSession> OpenVerifiedAsync(DurableAcceptanceStore ledger,
        DocumentDescriptor expected,
        CancellationToken ct)
    {
        DocumentStore documents = ledger.OpenExecutionDocumentReader();
        DocumentSession session = await documents.OpenAsync(expected.Id, ct: ct);
        if (session.Descriptor != expected || !session.Verification.CanonicalSegment)
        {
            session.Dispose();
            throw new InvalidDataException("Binary workflow document differs from admission.");
        }

        return session;
    }
}