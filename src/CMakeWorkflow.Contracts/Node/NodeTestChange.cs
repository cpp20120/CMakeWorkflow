namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeTestChange(string Id, NodeTestOutcome? Before, NodeTestOutcome? After);
