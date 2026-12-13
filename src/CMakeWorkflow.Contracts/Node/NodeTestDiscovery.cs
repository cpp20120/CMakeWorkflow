using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

/// <summary>Test identities and selection capabilities reported by a runner before execution.</summary>
public sealed record NodeTestDiscovery(
    int SchemaVersion,
    bool SelectSuite,
    bool SelectCase,
    bool SelectShard,
    ImmutableArray<NodeTestIdentity> Tests);