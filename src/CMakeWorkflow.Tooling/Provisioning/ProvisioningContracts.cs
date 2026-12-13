using System.Collections.Immutable;
using System.Text.Json.Serialization;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

public readonly record struct ProvisioningComponentId(string Value);

public readonly record struct ProvisioningProviderId(string Value);

public sealed record ProvisioningHost(ToolPlatform Platform, string Architecture);

public sealed record ProvisioningTarget(string OperatingSystem, string Architecture, string Abi)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Triple { get; init; }
}

public enum ProvisioningOrigin
{
    System,
    Managed
}

public sealed record ProvisioningVersionRange(string? MinimumInclusive, string? MaximumExclusive);

public sealed record ProvisioningValue(string Name, string Value);

public sealed record ProvisioningRequirement(
    ProvisioningComponentId Component,
    string? Version = null,
    ProvisioningProviderId? Provider = null,
    ProvisioningTarget? Target = null,
    ProvisioningCapabilities RequiredCapabilities = ProvisioningCapabilities.None,
    string? CandidateId = null,
    ImmutableArray<string>? RequiredVerification = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProvisioningVersionRange? VersionRange { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProvisioningOrigin? Origin { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProvisioningProviderId? PreferredProvider { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowProviderFallback { get; init; }
}

public sealed record ProvisioningCandidate(
    ProvisioningComponentId Component,
    ProvisioningProviderId Provider,
    string CandidateId,
    string Version,
    ProvisioningHost? Host,
    ProvisioningTarget? Target,
    ImmutableArray<ProvisioningRequirement> Dependencies,
    ImmutableArray<ProvisioningValue> Inputs,
    ImmutableArray<string> Verification,
    int Priority = 0,
    bool VersionIsExact = true)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProvisioningOrigin? Origin { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<ProvisioningTarget> CompatibleTargets { get; init; }
}

[Flags]
public enum ProvisioningCapabilities
{
    None = 0,
    Install = 1,
    Bind = 2,
    Reconcile = 4
}

public enum ProvisioningState
{
    AlreadySatisfied,
    Installed,
    Incomplete,
    VerificationFailed,
    RequiresElevation,
    RequiresUserAction,
    RequiresRestart,
    Interrupted,
    UnknownExternalOutcome,
    Unsupported,
    Failed
}

public enum ProvisioningMechanism
{
    ManagedArchive,
    PackageManager,
    SystemInstaller,
    Configuration
}

public enum ProvisioningPrivilege
{
    CurrentUser,
    Administrator,
    InstallerManaged
}

public enum ProvisioningRecovery
{
    InspectOnly,
    AtomicPublication
}

public sealed record ProvisioningInvocation(string Executable, ImmutableArray<string> Arguments);

public sealed record ProvisioningAction(
    ProvisioningMechanism Mechanism,
    string Operation,
    string? Executable,
    ImmutableArray<string> Arguments,
    ImmutableArray<ProvisioningValue> Inputs,
    ImmutableArray<string> Effects,
    ProvisioningPrivilege Permission,
    ImmutableArray<string> ExclusiveResources,
    string ExpectedInstance,
    ProvisioningRecovery Recovery,
    ProvisioningInvocation? Preparation = null);

public sealed record ProvisioningInstance(
    ProvisioningComponentId Component,
    ProvisioningProviderId Provider,
    string InstanceId,
    string Version,
    ImmutableArray<ProvisioningValue> Evidence);

public sealed record ProvisioningObservation(
    ProvisioningState State,
    ProvisioningInstance? Instance = null,
    string? Diagnostic = null,
    int? NativeExitCode = null);

public sealed record ProvisioningRecipe(string Id, string Revision);

public sealed record ProvisioningRequest(
    Guid OperationId,
    ProvisioningRecipe Recipe,
    ImmutableArray<ProvisioningRequirement> Requirements)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreferInstalled { get; init; }
}

public sealed record ProvisioningPlanEntry(
    ProvisioningCandidate Candidate,
    ProvisioningObservation Before,
    ProvisioningAction? Action);

public sealed record ProvisioningPlan(
    int SchemaVersion,
    ProvisioningHost Host,
    ProvisioningRequest Request,
    ImmutableArray<ProvisioningPlanEntry> Entries,
    string ResourceDirectory);

public sealed record ProvisioningOutcome(
    ProvisioningComponentId Component,
    ProvisioningObservation Observation);

public sealed record ProvisioningResult(
    ImmutableArray<ProvisioningOutcome> Outcomes,
    ProvisioningBinding? Binding);

public sealed record ProvisioningInventoryItem(
    ProvisioningCandidate Candidate,
    ProvisioningCapabilities Capabilities,
    ProvisioningObservation Observation);

/// <summary>Trusted host-side adapter. Inspection and planning are read-only.</summary>
public interface IProvisioningProvider
{
    ProvisioningProviderId Id { get; }
    ProvisioningCapabilities Capabilities { get; }

    Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken);

    Task<ProvisioningAction?> PlanAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken) =>
        Task.FromResult<ProvisioningAction?>(null);

    Task<ProvisioningObservation> ApplyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken) =>
        Task.FromResult(new ProvisioningObservation(ProvisioningState.Unsupported));

    Task<ProvisioningObservation> VerifyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken) => InspectAsync(candidate, cancellationToken);

    Task<ProvisioningObservation> ReconcileAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken) =>
        Task.FromResult(new ProvisioningObservation(ProvisioningState.Unsupported));

    Task<ImmutableArray<ProvisioningContribution>> BindAsync(ProvisioningCandidate candidate,
        ProvisioningInstance instance, CancellationToken cancellationToken) =>
        Task.FromResult(ImmutableArray<ProvisioningContribution>.Empty);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, GenerationMode = JsonSourceGenerationMode.Metadata,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(Dictionary<string, ArtifactSource>))]
[JsonSerializable(typeof(ProvisioningPlan))]
[JsonSerializable(typeof(ProvisioningRequest))]
[JsonSerializable(typeof(ProvisioningResult))]
[JsonSerializable(typeof(ImmutableArray<ProvisioningInventoryItem>))]
[JsonSerializable(typeof(ImmutableArray<ProvisioningOutcome>))]
public partial class ProvisioningJson : JsonSerializerContext;