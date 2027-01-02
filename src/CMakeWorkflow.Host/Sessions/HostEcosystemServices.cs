using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Host.Sessions;

// Typed, transport-independent services selected before a session opens.
// A tool store is a workspace/request input, never a global DI scope.
internal sealed record HostEcosystemServices(NodeEcosystemProvider Node, DotNetEcosystemProvider DotNet,
    Func<string?, NodeToolchainService> NodeToolchains, Func<string?, DotNetToolchainService> DotNetToolchains)
{
    internal static HostEcosystemServices Default { get; } = new(new(), new(),
        store => new NodeToolchainService(store), store => new DotNetToolchainService(store));
}
