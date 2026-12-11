namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodeDependency(string Name, string Specification, NodeDependencyKind Kind);
