using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeExternalTestReport(int SchemaVersion, ImmutableArray<NodeTestCase> Cases);
