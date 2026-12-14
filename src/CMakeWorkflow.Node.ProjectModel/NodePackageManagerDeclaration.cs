namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodePackageManagerDeclaration(
    string Raw,
    NodePackageManager? Manager,
    string? Version,
    string? Integrity);