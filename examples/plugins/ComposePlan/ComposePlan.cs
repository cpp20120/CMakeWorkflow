using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.PluginSdk;

namespace Examples;

public sealed class ComposePlan : IWorkflowPlugin<DockerWorkflowDefinition>
{
    public ValueTask<DockerWorkflowDefinition> CreateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new DockerWorkflowDefinition([
            new("version") { Docker = new(DockerOperationKind.ComposeVersion) },
            new("config") { Docker = new(DockerOperationKind.ComposeConfig) { Compose = new() }, Dependencies = ["version"] }
        ]));
    }
}
