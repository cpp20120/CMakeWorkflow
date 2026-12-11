namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodeVersionRequirement(NodeVersionKind Kind, string? Expression, string Source);
