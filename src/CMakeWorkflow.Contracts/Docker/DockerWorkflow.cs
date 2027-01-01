using System.Collections.Immutable;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;

namespace CMakeWorkflow.Contracts.Docker;

public enum DockerBackend
{
    Cli, EngineHttp, ComposeWorker
}

public sealed record DockerCleanupStatus(string NodeId, string State, string? ResourceId, string? Diagnostic);

public enum DockerOperationKind
{
    Unspecified, Version, ContextInspect, ImageBuild, ImagePull, ImageInspect,
    ContainerCreate, ContainerStart, ContainerStop, ContainerInspect, ContainerWait, ContainerRemove,
    ContainerLogs, ContainerExec, NetworkCreate, NetworkInspect, NetworkRemove,
    VolumeCreate, VolumeInspect, VolumeRemove, ComposeVersion, ComposeConfig, ComposeBuild,
    ComposePull, ComposeUp, ComposeReady, ComposeStart, ComposeStop, ComposeRestart, ComposeDown,
    ComposePs, ComposeLogs, ComposeExec, ComposeJob,
    ListOwnedContainers, ListOwnedNetworks, ListOwnedVolumes
}

public sealed record ComposeProject
{
    public ImmutableArray<string> Files { get; init => field = value.IsDefault ? [] : value; } = [];
    public ImmutableArray<string> Profiles { get; init => field = value.IsDefault ? [] : value; } = [];
    public ImmutableArray<string> EnvironmentFiles { get; init => field = value.IsDefault ? [] : value; } = [];
}

public sealed record DockerExecutionSpec(DockerOperationKind Kind)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DockerBackend Backend { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CleanupOnExit { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DaemonId { get; init; }

    public string? Context { get; init; }
    public string? Endpoint { get; init; }
    public string? Image { get; init; }
    public string? Service { get; init; }
    public string Directory { get; init => field = value ?? "."; } = ".";
    public ComposeProject? Compose { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InspectOperationId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ComposeLabels { get; init; }

    public bool AuthorizeRemoval { get; init; }
}

public sealed record DockerWorkflowStep(string Id)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CMakeBuildDirectory { get; init; }

    public DockerExecutionSpec? Docker { get; init; }
    public NodeExecutionSpec? Node { get; init; }
    public DotNetExecutionSpec? DotNet { get; init; }
    public ImmutableArray<string> Arguments { get; init => field = value.IsDefault ? [] : value; } = [];
    public ImmutableArray<string> Dependencies { get; init => field = value.IsDefault ? [] : value; } = [];
    public ImmutableArray<string> Resources { get; init => field = value.IsDefault ? [] : value; } = [];
    public bool Exclusive { get; init; }
    public int? TimeoutSeconds { get; init; }
}

public sealed record DockerWorkflowDefinition(ImmutableArray<DockerWorkflowStep> Nodes)
{
    public int SchemaVersion { get; init; } = 1;
    public string Domain { get; init; } = "process";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DockerWorkflowDefinition))]
[JsonSerializable(typeof(DockerExecutionSpec))]
public partial class DockerWorkflowJson : JsonSerializerContext;
