using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeTestEvidence(
    int SchemaVersion,
    string SourceSha256,
    NodeTestReportFormat Format,
    bool ProcessSucceeded,
    ImmutableArray<NodeTestCase> Cases);