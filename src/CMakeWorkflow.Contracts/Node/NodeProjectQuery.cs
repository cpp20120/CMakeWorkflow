namespace CMakeWorkflow.Contracts.Node;

/// <summary>Inspects Host workspace packages and optionally resolves one package against the Host catalog.</summary>
public sealed record NodeProjectQuery(string? Project = null, string? ToolchainLock = null);
