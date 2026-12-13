using System.Collections.Immutable;
using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.DotNet.Tooling;

public sealed record DotNetToolchainInstallation(
    string LockSha256,
    ProvisioningHost Host,
    string SdkVersion,
    string DotNetExecutable,
    string SdkRoot)
{
    public DotNetRuntimeKind? Runtime { get; init; }
    public string? RuntimeVersion { get; init; }
    public string? RuntimeDotNetExecutable { get; init; }
    public string? RuntimeRoot { get; init; }
    public DotNetSdkWorkload? Workload { get; init; }

    /// <summary>Creates explicit SDK and NuGet paths while retaining host system utilities.</summary>
    public IReadOnlyDictionary<string, string> CreateEnvironment(string cliHome, string packageStore)
    {
        string home = Path.GetFullPath(cliHome);
        string packages = Path.GetFullPath(packageStore);
        string sdkRoot = Path.GetFullPath(SdkRoot);
        string systemPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string bin = Path.GetDirectoryName(DotNetExecutable)!;
        string path = string.IsNullOrEmpty(systemPath) ? bin : bin + Path.PathSeparator + systemPath;
        ImmutableDictionary<string, string>.Builder values =
            ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        values["PATH"] = path;
        values["DOTNET_ROOT"] = sdkRoot;
        values["DOTNET_ROOT(x86)"] = sdkRoot;
        values["DOTNET_CLI_HOME"] = home;
        values["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        values["DOTNET_NOLOGO"] = "1";
        values["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        values["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        values["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        values["NUGET_PACKAGES"] = packages;
        return values.ToImmutable();
    }
}