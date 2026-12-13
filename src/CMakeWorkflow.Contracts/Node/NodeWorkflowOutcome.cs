using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace CMakeWorkflow.Contracts.Node;

/// <summary>Verified terminal outcome of an admitted Node.js workflow.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record NodeWorkflowOutcome(
    int SchemaVersion,
    string Domain,
    string SnapshotSha256,
    string Status,
    DateTimeOffset? FinishedAt,
    ImmutableArray<NodeStepOutcome> Nodes);