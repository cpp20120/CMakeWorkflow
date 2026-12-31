using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Execution;

internal static class DockerProcessAdapter
{
    internal static string Identity(string operationId) =>
        "cmwf-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operationId)))[..32];

    internal static ProcessStartInfo Prepare(ProcessWorkflowNode node, WorkspaceReadPaths paths, string operationId)
    {
        DockerExecutionSpec spec = node.Docker!;
        string name = Identity(operationId);
        const string owner = "{{index .Labels \"org.cmakeworkflow.run\"}}";
        string label = "org.cmakeworkflow.run=" + name;
        ProcessStartInfo info = new("docker")
        {
            WorkingDirectory = paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.Directory)),
            UseShellExecute = false
        };
        // Do not allow inherited Compose selectors to silently change the target.
        foreach (string key in info.Environment.Keys.Where(key =>
                     key.StartsWith("COMPOSE_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _ = info.Environment.Remove(key);
        }

        _ = info.Environment.Remove("DOCKER_API_VERSION");
        if (spec.Context is not null || spec.Endpoint is not null)
        {
            _ = info.Environment.Remove("DOCKER_HOST");
            _ = info.Environment.Remove("DOCKER_CONTEXT");
            info.ArgumentList.Add(spec.Context is null ? "--host" : "--context");
            info.ArgumentList.Add(spec.Context ?? spec.Endpoint!);
        }

        string[] command = spec.Kind switch
        {
            DockerOperationKind.Version => ["version", "--format", "{{json .}}"],
            ContextInspect => ["context", "show"],
            ImageBuild => ["build", "--label", label, "--tag", spec.Image!, "."],
            ImagePull => ["image", "pull", spec.Image!],
            ImageInspect => ["image", "inspect", "--format", "{{json .Id}}", spec.Image!],
            ContainerCreate => ["container", "create", "--name", name, "--label", label, spec.Image!, .. node.Arguments ?? []],
            ContainerStart => ["container", "start", name],
            ContainerStop => ["container", "stop", name],
            ContainerInspect => ["container", "inspect", "--format", "{{index .Config.Labels \"org.cmakeworkflow.run\"}} {{.State.Status}}", name],
            ContainerWait => ["container", "wait", name],
            ContainerRemove => ["container", "rm", name],
            ContainerLogs => ["container", "logs", name],
            ContainerExec => ["container", "exec", "--", name, .. node.Arguments!],
            NetworkCreate => ["network", "create", "--label", label, name],
            NetworkInspect => ["network", "inspect", "--format", owner + " {{.Id}}", name],
            NetworkRemove => ["network", "rm", name],
            VolumeCreate => ["volume", "create", "--label", label, name],
            VolumeInspect => ["volume", "inspect", "--format", owner + " {{.Name}}", name],
            VolumeRemove => ["volume", "rm", name],
            ComposeVersion => ["compose", "version", "--short"],
            ComposeConfig or ComposeBuild or ComposePull or ComposeUp or ComposeReady or ComposeStart or ComposeStop or ComposeRestart or ComposeDown or ComposePs or ComposeLogs or ComposeExec or ComposeJob => ComposeAdapter.Command(spec, name, info.WorkingDirectory, paths, node.Arguments),
            Unspecified => throw new InvalidDataException("Missing Docker operation."),
            _ => throw new InvalidDataException("Invalid Docker operation.")
        };
        foreach (string argument in command)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }
}
