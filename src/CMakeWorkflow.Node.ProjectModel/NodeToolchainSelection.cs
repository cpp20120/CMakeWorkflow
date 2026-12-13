namespace CMakeWorkflow.Node.ProjectModel;

/// <summary>Explicit selections supplied by the caller acting for the Workspace.</summary>
public sealed record NodeToolchainSelection(
    NodePackageManager? Manager = null,
    string? RuntimeVersion = null,
    string? PackageManagerVersion = null);