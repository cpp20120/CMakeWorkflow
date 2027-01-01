using System.Reflection;
using System.Text.Json;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Framework;
using CMakeWorkflow.Host.Execution;

namespace CMakeWorkflow.Commands;

internal static class PluginCommand
{
    internal static async Task<int> AuthorAsync(string assembly, string output, CancellationToken cancellationToken)
    {
        string path = Path.GetFullPath(output);
        DockerWorkflowDefinition graph;
        try
        {
            graph = await PluginLoader.CreateAsync<DockerWorkflowDefinition>(assembly, cancellationToken);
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
        return 0;
    }
}
