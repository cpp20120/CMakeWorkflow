namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeTestIdentity(string Id, string Suite, string Name, string? Source = null, int? Line = null);
