using System.Reflection;
using System.Text.Json;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Host.Execution;

namespace CMakeWorkflow.Commands;

internal sealed class PluginCommand : IApplicationCommand<PluginAuthorArguments, PluginAuthorResult>
{
    public ApplicationCommandDescriptor Descriptor { get; } = new("plugin.author", new Version(1, 0), "Author a workflow through a trusted plugin");

    public async Task<PluginAuthorResult> ExecuteAsync(PluginAuthorArguments request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string path = Path.GetFullPath(request.Output);
        DockerWorkflowDefinition graph;
        try
        {
            graph = await PluginLoader.CreateAsync<DockerWorkflowDefinition>(request.Assembly, cancellationToken);
        }
        catch (Exception error) when (error is BadImageFormatException or ReflectionTypeLoadException
            or TargetInvocationException or MissingMethodException or TypeLoadException)
        {
            throw new InvalidDataException($"Cannot load authoring plugin: {error.Message}", error);
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(graph, DockerWorkflowJson.Default.DockerWorkflowDefinition);
        _ = ProcessWorkflowDomain.ReadPlan(bytes, new(Path.GetDirectoryName(path)!));
        cancellationToken.ThrowIfCancellationRequested();
        await using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes, cancellationToken);
        return new(0, path);
    }
}
