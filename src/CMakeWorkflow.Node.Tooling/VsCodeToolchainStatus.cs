namespace CMakeWorkflow.Node.Tooling;

public sealed record VsCodeToolchainStatus(
    int SchemaVersion,
    string LockSha256,
    VsCodeDistribution Distribution,
    bool Installed,
    string? Executable,
    string? Diagnostic);