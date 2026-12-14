using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodeDependencyEdge(
    EcosystemProjectId Source,
    NodeDependency Declaration,
    NodeDependencyBinding Binding,
    EcosystemProjectId? Target);