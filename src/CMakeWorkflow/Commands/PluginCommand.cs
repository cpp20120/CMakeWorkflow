using CMakeWorkflow.Application;
using CMakeWorkflow.PluginSdk;

namespace CMakeWorkflow.Commands;

internal sealed class PluginCommand(ITrustedPluginService plugins) : IApplicationCommand<PluginAuthorArguments, PluginAuthorResult>
{
    public ApplicationCommandDescriptor Descriptor { get; } = new("plugin.author", new Version(1, 0), "Author a workflow through a trusted plugin");

    public async Task<PluginAuthorResult> ExecuteAsync(PluginAuthorArguments request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AuthoredWorkflowArtifact artifact = await plugins.AuthorJsonAsync(new(request.Assembly, request.Output), cancellationToken);
        return new(0, artifact.Path);
    }
}
