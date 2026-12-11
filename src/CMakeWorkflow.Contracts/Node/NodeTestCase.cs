namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeTestCase(string Id, string Suite, string Name, NodeTestOutcome Outcome, int Attempt = 1,
    double? DurationSeconds = null, string? Message = null, string? Source = null, int? Line = null);
