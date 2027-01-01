using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Execution;

internal sealed record DockerLaunch(ProcessStartInfo Info, ReadOnlyMemory<byte> Input = default);

internal static class DockerProcessAdapter
{
    private static readonly ComposeAdapter Compose = new();

    internal static string Identity(string operationId) =>
        "cmwf-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operationId)))[..32];

    internal static async Task<DockerLaunch> PrepareAsync(ProcessWorkflowNode node, ProcessWorkflowManifest manifest,
        IReadOnlyDictionary<string, ProcessNodeReport> reports, WorkspaceReadPaths paths, string output,
        string operationId, CancellationToken cancellationToken)
    {
        DockerExecutionSpec spec = node.Docker!;
        bool worker = spec.Backend == DockerBackend.ComposeWorker;
        string executable = worker ? await ComposeWorkerAdapter.ResolveAsync(cancellationToken) : "docker";
        string target = await DockerResourceIdentity.ResolveAsync(node, manifest, reports, paths, output, operationId,
            cancellationToken);
        string name = spec.DaemonId is null
            ? Identity(operationId)
            : await ComposeOwnership.BindAsync(node, manifest, paths, operationId, target, cancellationToken);
        const string owner = "{{index .Labels \"org.cmakeworkflow.run\"}}";
        string label = "org.cmakeworkflow.run=" + name;
        ProcessStartInfo info = new(executable)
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
        if (worker)
        {
            _ = info.Environment.Remove("DOCKER_CONTEXT");
            _ = info.Environment.Remove("DOCKER_HOST");
            _ = info.Environment.Remove("DOCKER_TLS_VERIFY");
            _ = info.Environment.Remove("DOCKER_CERT_PATH");
            _ = info.Environment.Remove("DOCKER_TLS");
            _ = info.Environment.Remove("PWD");
            foreach (string value in new ComposeWorkerAdapter().Command(spec, name, info.WorkingDirectory, paths,
                         node.Arguments))
            {
                info.ArgumentList.Add(value);
            }

            return new(info);
        }

        if (spec.Compose is not null && spec.DaemonId is not null)
        {
            ComposeRemote.ConfigureCredentials(info, spec, paths);
        }

        if (spec.Endpoint?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true)
        {
            return await ComposeRemote.PrepareAsync(info, spec, name, paths, node.Arguments, cancellationToken);
        }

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
            ContainerStart => ["container", "start", target],
            ContainerStop => ["container", "stop", target],
            ContainerInspect => ["container", "inspect", "--format", "{{index .Config.Labels \"org.cmakeworkflow.run\"}} {{.State.Status}}", target],
            ContainerWait => ["container", "wait", target],
            ContainerRemove => ["container", "rm", target],
            ContainerLogs => ["container", "logs", target],
            ContainerExec => ["container", "exec", "--", target, .. node.Arguments!],
            NetworkCreate => ["network", "create", "--label", label, target],
            NetworkInspect => ["network", "inspect", "--format", owner + " {{.Id}}", target],
            NetworkRemove => ["network", "rm", target],
            VolumeCreate => ["volume", "create", "--label", label, "--label", "org.cmakeworkflow.intent=" + target, target],
            VolumeInspect => ["volume", "inspect", "--format", "{{if eq (index .Labels \"org.cmakeworkflow.intent\") .Name}}" + owner + " {{.Name}}{{end}}", target],
            VolumeRemove => ["volume", "rm", target],
            ListOwnedContainers => ["container", "ls", "--all", "--no-trunc", "--filter",
                DockerResourceIdentity.InventoryFilter(spec, paths), "--format",
                """{"id":{{json .ID}},"names":{{json .Names}},"state":{{json .State}}}"""],
            ListOwnedNetworks => ["network", "ls", "--no-trunc", "--filter",
                DockerResourceIdentity.InventoryFilter(spec, paths), "--format",
                """{"id":{{json .ID}},"name":{{json .Name}}}"""],
            ListOwnedVolumes => ["volume", "ls", "--filter", DockerResourceIdentity.InventoryFilter(spec, paths),
                "--format", """{"name":{{json .Name}},"driver":{{json .Driver}}}"""],
            ComposeVersion => ["compose", "version", "--short"],
            ComposeConfig or ComposeBuild or ComposePull or ComposeUp or ComposeReady or ComposeStart or ComposeStop or ComposeRestart or ComposeDown or ComposePs or ComposeLogs or ComposeExec or ComposeJob => Compose.Command(spec, name, info.WorkingDirectory, paths, node.Arguments),
            Unspecified => throw new InvalidDataException("Missing Docker operation."),
            _ => throw new InvalidDataException("Invalid Docker operation.")
        };
        foreach (string argument in command)
        {
            info.ArgumentList.Add(argument);
        }

        return new(info);
    }
}
