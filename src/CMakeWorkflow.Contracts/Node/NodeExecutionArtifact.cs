namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeExecutionArtifact(
    string Name,
    string Path,
    bool Required = true,
    NodeTestReportFormat? ReportFormat = null);