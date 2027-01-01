using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Execution;

internal static class DockerProcessContract
{
    internal static void Validate(ProcessWorkflowNode node, WorkspaceReadPaths? paths)
    {
        DockerExecutionSpec spec = node.Docker!;
        DockerOperationKind kind = spec.Kind;
        bool http = spec.Backend == DockerBackend.EngineHttp;
        if (!Enum.IsDefined(spec.Backend))
        {
            throw new InvalidDataException("Unknown Docker backend.");
        }

        if (spec.Backend == DockerBackend.ComposeWorker)
        {
            bool offline = kind is ComposeVersion or ComposeConfig;
            if (spec.Context is not null ||
                (offline ? spec.Endpoint is not null || spec.DaemonId is not null || spec.CleanupOnExit
                    : !Operand(spec.Endpoint) || !Operand(spec.DaemonId) || spec.CleanupOnExit != (kind is ComposeUp or ComposeJob) ||
                      kind is not (ComposeUp or ComposeReady or ComposeStart or ComposeStop or ComposeRestart or
                          ComposePs or ComposeExec or ComposeJob or ComposeDown or ComposeBuild or ComposePull or ComposeLogs)))
            {
                throw new InvalidDataException("Unsupported Compose worker operation or daemon binding.");
            }
        }
        else if (http)
        {
            if (spec.Context is not null || !Operand(spec.Endpoint) ||
                kind is not (DockerOperationKind.Version or ContainerCreate or NetworkCreate or ContainerStart or
                    ContainerInspect or NetworkInspect or ContainerWait or ContainerStop or ImageInspect or
                    VolumeCreate or VolumeInspect or VolumeRemove or ContainerRemove or NetworkRemove or
                    ContainerLogs or ContainerExec or ImagePull or ImageBuild) ||
                (kind != DockerOperationKind.Version && !Operand(spec.DaemonId)) ||
                (spec.CleanupOnExit && kind is not (ContainerCreate or NetworkCreate)))
            {
                throw new InvalidDataException("Engine HTTP requires a supported operation, explicit endpoint and daemon ID for resource operations.");
            }
        }
        else if (spec.CleanupOnExit || spec.DaemonId is not null)
        {
            bool managedProject = kind is ComposeUp or ComposeReady or ComposeStart or ComposeStop or
                ComposeRestart or ComposePs or ComposeExec or ComposeLogs or ComposeBuild or ComposePull or
                ComposeDown or ComposeJob;
            bool volume = kind is VolumeCreate or VolumeInspect or VolumeRemove;
            if ((!managedProject && !volume) || !Operand(spec.DaemonId) || !Operand(spec.Endpoint) ||
                spec.CleanupOnExit != (kind is ComposeUp or ComposeJob))
            {
                throw new InvalidDataException("Pinned CLI operations require an explicit endpoint. ComposeUp and ComposeJob require project cleanup.");
            }
        }

        bool inventory = kind is ListOwnedContainers or ListOwnedNetworks or ListOwnedVolumes;
        if (inventory
                ? !Guid.TryParseExact(spec.InspectOperationId, "N", out Guid prior) ||
                  prior.ToString("N") != spec.InspectOperationId
                : spec.InspectOperationId is not null || spec.ComposeLabels)
        {
            throw new InvalidDataException("Expected a canonical prior operation ID only on Docker inventory steps.");
        }

        if (node.Executable is not null || node.WorkingDirectory is not null || node.Environment is not null ||
            !Enum.IsDefined(kind) || kind == Unspecified || !Operand(spec.Directory) ||
            (spec.Context is not null && !Operand(spec.Context)) ||
            (spec.Endpoint is { } endpoint && (spec.Context is not null ||
                !(((http || spec.Backend == DockerBackend.ComposeWorker) && SecureEndpoint(endpoint)) ||
                  (spec.Backend == DockerBackend.Cli && spec.DaemonId is not null &&
                   kind is >= ComposeBuild and <= ComposeJob && ComposeOrigin(endpoint)) ||
                  endpoint.StartsWith("unix:///", StringComparison.Ordinal) ||
                  endpoint.StartsWith("npipe:////./pipe/", StringComparison.Ordinal)) || !Operand(endpoint))) ||
            (kind is ImageBuild or ImagePull or ImageInspect or ContainerCreate
                ? !Operand(spec.Image) || (spec.Image.Contains('@', StringComparison.Ordinal) && !spec.Image.Contains("@sha256:", StringComparison.Ordinal))
                : spec.Image is not null) ||
            (kind is ComposeExec or ComposeJob ? !Operand(spec.Service) : spec.Service is not null) ||
            (kind is ContainerExec or ComposeExec && node.Arguments is not { Count: > 0 }) ||
            (node.Arguments is { Count: > 0 } && kind is not (ContainerCreate or ContainerExec or ComposeExec)) ||
            node.Arguments?.Any(arg => arg.Contains('\0', StringComparison.Ordinal)) == true ||
            (kind is ContainerRemove or VolumeRemove or NetworkRemove or ComposeDown) != spec.AuthorizeRemoval ||
            (kind is >= ComposeConfig and <= ComposeJob) != (spec.Compose is not null))
        {
            throw new InvalidDataException("Invalid Docker operation, operand or removal authorization.");
        }

        CheckPath(spec.Directory, true);
        if (spec.Compose is { } project)
        {
            if (project.Files.IsDefault || project.Profiles.IsDefault || project.EnvironmentFiles.IsDefault ||
                project.Files.Length + project.Profiles.Length + project.EnvironmentFiles.Length > 128 ||
                project.Profiles.Any(profile => !Operand(profile)))
            {
                throw new InvalidDataException("Invalid Compose project selection.");
            }

            foreach (string file in project.Files.Concat(project.EnvironmentFiles))
            {
                CheckPath(file);
            }
        }

        void CheckPath(string path, bool directory = false)
        {
            if (!Operand(path) || Path.IsPathRooted(path) || path.Split('/', '\\').Contains("..") ||
                path.Contains(':', StringComparison.Ordinal))
            {
                throw new InvalidDataException("Expected a workspace-relative Docker input.");
            }

            _ = paths?.Require(Path.Combine(paths.WorkspaceDirectory, spec.Directory, directory ? "." : path));
        }
    }

    internal static bool ComposeOrigin(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Port > 0 &&
        endpoint == $"https://{uri.Host}:{uri.Port}";

    private static bool SecureEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private static bool Operand([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 && value[0] != '-' && !value.Any(char.IsControl);

    internal static void ValidateOwnership(Dictionary<string, ProcessWorkflowNode> table)
    {
        if (table.Values.Count(step => step.Docker is { Kind: ComposeUp or ComposeJob, CleanupOnExit: true }) > 1)
        {
            throw new InvalidDataException("Only one automatically managed Compose project is allowed per workflow.");
        }

        foreach (ProcessWorkflowNode node in table.Values)
        {
            if (node.Docker is not { } target)
            {
                continue;
            }

            DockerOperationKind owner = target.Kind switch
            {
                ContainerRemove => ContainerInspect,
                ContainerStart or ContainerStop or ContainerInspect or ContainerWait or ContainerLogs or ContainerExec => ContainerCreate,
                NetworkInspect => NetworkCreate,
                NetworkRemove => NetworkInspect,
                VolumeInspect => VolumeCreate,
                VolumeRemove => VolumeInspect,
                ComposeReady or ComposeStart or ComposeStop or ComposeRestart or ComposeDown or ComposePs or ComposeLogs or ComposeExec => ComposeUp,
                ListOwnedContainers or ListOwnedNetworks or ListOwnedVolumes or
                Unspecified or DockerOperationKind.Version or ContextInspect or ImageBuild or ImagePull or ImageInspect or ContainerCreate or NetworkCreate or VolumeCreate or ComposeVersion or ComposeConfig or ComposeBuild or ComposePull or ComposeUp or ComposeJob => Unspecified,
                _ => throw new InvalidDataException("Unknown Docker operation.")
            };
            if (owner == Unspecified)
            {
                continue;
            }

            _ = RequireProducer(table, node, owner);
        }
    }

    internal static string RequireProducer(Dictionary<string, ProcessWorkflowNode> table, ProcessWorkflowNode node,
        DockerOperationKind owner)
    {
        DockerExecutionSpec target = node.Docker!;
        Stack<string> pending = new(node.Dependencies ?? []);
        HashSet<string> seen = new(StringComparer.Ordinal);
        string? match = null;
        while (pending.TryPop(out string? id))
        {
            if (!seen.Add(id) || !table.TryGetValue(id, out ProcessWorkflowNode? dependency))
            {
                continue;
            }

            if (dependency.Docker is { } producer && producer.Kind == owner &&
                producer.Backend == target.Backend && producer.DaemonId == target.DaemonId &&
                producer.Context == target.Context && producer.Endpoint == target.Endpoint &&
                producer.Directory == target.Directory && SameProject(producer.Compose, target.Compose))
            {
                if (match is not null && owner is ContainerCreate or NetworkCreate or VolumeCreate)
                {
                    throw new InvalidDataException($"Ambiguous Docker {owner} dependencies.");
                }

                match = id;
                continue;
            }

            foreach (string parent in dependency.Dependencies ?? [])
            {
                pending.Push(parent);
            }
        }

        return match ?? throw new InvalidDataException($"Docker step requires a matching {owner} dependency.");
    }

    private static bool SameProject(ComposeProject? left, ComposeProject? right) =>
        left is null ? right is null : right is not null && left.Files.SequenceEqual(right.Files) &&
        left.Profiles.SequenceEqual(right.Profiles) && left.EnvironmentFiles.SequenceEqual(right.EnvironmentFiles);
}
