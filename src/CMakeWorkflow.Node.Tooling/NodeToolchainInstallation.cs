using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.Node.Tooling;

public sealed record NodeToolchainInstallation(
    string LockSha256,
    ProvisioningHost Host,
    NodeRuntimeDistribution Runtime,
    NodeManagerDistribution PackageManager,
    NodeEnvironmentBinding Environment);