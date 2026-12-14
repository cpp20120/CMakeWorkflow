using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace CMakeWorkflow.Tooling.Provisioning;

public enum NativeCompiler
{
    Msvc,
    ClangCl,
    AppleClang,
    Clang
}

public enum NativeSdkPolicy
{
    PreferInstalled,
    SystemOnly,
    ManagedOnly
}

/// <summary>One compiler and SDK selection for the current process host.</summary>
public sealed record NativeToolchainOptions(
    Guid OperationId,
    ProvisioningTarget Target,
    NativeCompiler Compiler,
    string? CompilerVersion = null,
    string? SdkVersion = null,
    ProvisioningVersionRange? SdkRange = null,
    NativeSdkPolicy SdkPolicy = NativeSdkPolicy.PreferInstalled,
    string? VisualStudioInstance = null,
    string? MsvcToolset = null,
    string? DeveloperDirectory = null,
    string? DeploymentTarget = null,
    string? StandaloneCompiler = null,
    bool IncludeManagedBuildTools = false,
    bool AllowManagedSdkFallback = false,
    bool UseManagedCompiler = false,
    string? VisualStudioBootstrapper = null,
    string? VisualStudioInstallDirectory = null,
    bool VisualStudioBuildTools = false,
    string? AppleCltUpdateLabel = null);

public sealed record NativeToolchainProbe(string Step, bool Passed, string Evidence);

public sealed record NativeToolchainVerification(
    bool Ready,
    ImmutableArray<NativeToolchainProbe> Probes,
    string? ExecutionFingerprint);

public sealed record NativeToolchainLockReceipt(
    string PortableIdentity,
    string ExecutionLockSha256,
    string ExecutionFingerprint);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(NativeToolchainOptions))]
[JsonSerializable(typeof(NativeToolchainLockReceipt))]
[JsonSerializable(typeof(NativeToolchainVerification))]
internal sealed partial class NativeToolchainJson : JsonSerializerContext;