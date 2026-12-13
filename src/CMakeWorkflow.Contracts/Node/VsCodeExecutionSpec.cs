namespace CMakeWorkflow.Contracts.Node;

public sealed record VsCodeExecutionSpec(
    string DistributionLock,
    string TestWorkspace,
    string? TestEntry = null,
    VsCodeDisplayPolicy Display = VsCodeDisplayPolicy.Desktop);