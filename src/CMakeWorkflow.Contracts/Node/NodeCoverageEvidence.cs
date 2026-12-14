using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeCoverageEvidence(
    int SchemaVersion,
    string SourceSha256,
    ImmutableArray<NodeCoverageEntry> Entries);