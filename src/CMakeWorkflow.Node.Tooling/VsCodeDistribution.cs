using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Node.Tooling;

public sealed record VsCodeDistribution(
    VsCodeChannel Channel,
    string Version,
    string Commit,
    ManagedToolRelease Release,
    string Executable,
    long ExpandedByteLimit = 0);