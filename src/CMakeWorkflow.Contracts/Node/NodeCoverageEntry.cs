namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeCoverageEntry(string Source, int Line, long? Hits, string? Branch = null);
