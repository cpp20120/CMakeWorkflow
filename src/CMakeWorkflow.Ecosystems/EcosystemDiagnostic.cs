namespace CMakeWorkflow.Ecosystems;

public sealed record EcosystemDiagnostic(string Code, string Path, string Message, bool IsError = true);
