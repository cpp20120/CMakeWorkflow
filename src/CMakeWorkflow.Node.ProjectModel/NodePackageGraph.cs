using System.Collections.Immutable;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodePackageGraph(
    ImmutableArray<NodeDependencyEdge> Edges,
    ImmutableArray<ImmutableArray<EcosystemProjectId>> Cycles);