using System.Text.Json;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Execution;

internal interface IComposeBackend
{
    string[] Command(DockerExecutionSpec spec, string projectName, string directory,
        WorkspaceReadPaths paths, List<string>? arguments);
}

internal sealed class ComposeAdapter : IComposeBackend
{
    private static readonly string[] Defaults = ["compose.yaml", "compose.yml", "docker-compose.yml", "docker-compose.yaml"];

    public string[] Command(DockerExecutionSpec spec, string projectName, string directory,
        WorkspaceReadPaths paths, List<string>? arguments)
    {
        ComposeProject project = spec.Compose!;
        List<string> options = ["compose", "--ansi", "never", "--project-name", projectName];
        RequireLocalProject(project, directory, paths);

        foreach (string file in project.Files)
        {
            options.AddRange(["--file", paths.Require(Path.Combine(directory, file))]);
        }

        foreach (string file in project.EnvironmentFiles)
        {
            options.AddRange(["--env-file", paths.Require(Path.Combine(directory, file))]);
        }

        foreach (string profile in project.Profiles)
        {
            options.AddRange(["--profile", profile]);
        }

        return [.. options, .. Operation(spec, arguments)];
    }

    internal static string[] Operation(DockerExecutionSpec spec, List<string>? arguments) =>
        spec.Kind switch
        {
            ComposeConfig => ["config", "--format", "json"],
            ComposeBuild => ["build"],
            ComposePull => ["pull"],
            ComposeUp => ["up", "--detach"],
            ComposeReady => ["up", "--wait", "--no-recreate", "--no-build"],
            ComposeStart => ["start"],
            ComposeStop => ["stop"],
            ComposeRestart => ["restart"],
            ComposeDown => ["down"],
            ComposePs => ["ps", "--all", "--format", "json"],
            ComposeLogs => ["logs", "--no-color"],
            ComposeExec => ["exec", "-T", "--", spec.Service!, .. arguments!],
            ComposeJob => ["up", "--exit-code-from", spec.Service!, spec.Service!],
            ListOwnedContainers or ListOwnedNetworks or ListOwnedVolumes or
            Unspecified or DockerOperationKind.Version or ContextInspect or ImageBuild or ImagePull or ImageInspect or ContainerCreate or ContainerStart or ContainerStop or ContainerInspect or ContainerWait or ContainerRemove or ContainerLogs or ContainerExec or NetworkCreate or NetworkInspect or NetworkRemove or VolumeCreate or VolumeInspect or VolumeRemove or ComposeVersion => throw new InvalidDataException("Expected a Compose project operation."),
            _ => throw new InvalidDataException("Unknown Compose operation.")
        };

    internal static void RequireLocalProject(ComposeProject project, string directory, WorkspaceReadPaths paths)
    {
        if (project.Files.IsEmpty && !Defaults
                .Any(file => File.Exists(paths.Require(Path.Combine(directory, file)))))
        {
            throw new InvalidDataException("No Compose file in the selected directory.");
        }
    }

    // Only the dependency graph is evidence. Resolved environment and command values may contain secrets.
    internal static void WriteGraph(ReadOnlyMemory<byte> bytes, Stream destination)
    {
        using JsonDocument document = JsonDocument.Parse(bytes);
        using Utf8JsonWriter writer = new(destination);
        writer.WriteStartObject();
        foreach (JsonProperty service in document.RootElement.GetProperty("services").EnumerateObject())
        {
            writer.WriteStartObject(service.Name);
            if (service.Value.TryGetProperty("depends_on", out JsonElement dependencies))
            {
                foreach (JsonProperty dependency in dependencies.EnumerateObject())
                {
                    writer.WriteString(dependency.Name, dependency.Value.GetProperty("condition").GetString());
                }
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }
}
