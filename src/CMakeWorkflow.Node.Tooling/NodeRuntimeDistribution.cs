using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Node.Tooling;

public sealed record NodeRuntimeDistribution(
    ManagedToolRelease Distribution,
    string Executable,
    string BundledNpmVersion,
    string BundledNpmEntryPoint);