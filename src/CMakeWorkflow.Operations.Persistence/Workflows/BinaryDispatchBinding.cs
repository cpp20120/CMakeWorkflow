using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Toolchains;

namespace CMakeWorkflow.Host.Workflows;

internal static class BinaryDispatchBinding
{
    internal static byte[] Encode(AcceptedWorkflow accepted, BinaryWorkflowInput input, WorkflowPlan plan,
        IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains,
        IReadOnlyDictionary<string, CompilerCacheProfile> cache, string? sourceSnapshotId, bool documentPlan) =>
        WorkflowDispatchBinding.Encode(accepted.OperationId, accepted.WorkspaceId, accepted.RequestDigest,
            input.Document.Id.Value, input.Document.Blob.Value, input.Document.Canonical?.Value,
            input.ManifestPath, input.ResultsDirectory, input.Jobs, plan, toolchains, cache, sourceSnapshotId,
            documentPlan);

    internal static string Identity(ReadOnlySpan<byte> bytes, bool documentPlan = false) =>
        WorkflowDispatchBinding.Identity(bytes, documentPlan);
}