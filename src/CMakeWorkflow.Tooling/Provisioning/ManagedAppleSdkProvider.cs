using System.Collections.Immutable;
using System.Text.Json;

namespace CMakeWorkflow.Tooling.Provisioning;

/// <summary>Registers a reviewed local macOS SDK tarball for a selected macOS execution host and target.</summary>
public static class ManagedAppleSdkProvider
{
    internal const string Component = "managed-apple-sdk";
    private const string Provider = "local-apple-sdk";

    public static (IProvisioningProvider Provider, ProvisioningCandidate Candidate) Register(
        VerifiedLocalNativeBundle bundle, string hostArchitecture, string targetArchitecture)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ValidateArchitecture(hostArchitecture, nameof(hostArchitecture));
        ValidateArchitecture(targetArchitecture, nameof(targetArchitecture));
        return bundle.Register(Component, Provider, new(Tools.ToolPlatform.MacOS, hostArchitecture),
            new("macos", targetArchitecture, "darwin")
            {
                Triple = targetArchitecture == "arm64" ? "arm64-apple-darwin" : "x86_64-apple-darwin"
            }, []);
    }

    private static void ValidateArchitecture(string architecture, string parameter)
    {
        if (architecture is not ("arm64" or "x64"))
        {
            throw new ArgumentOutOfRangeException(parameter, architecture,
                "A macOS SDK requires arm64 or x64 architecture.");
        }
    }

    internal static void VerifyLayout(string root, string version)
    {
        if (!AppleToolchainProvider.HasSdkLayout(root))
        {
            throw new InvalidDataException("The local Apple archive is missing the macOS SDK layout.");
        }

        using FileStream file = File.OpenRead(Path.Combine(root, "SDKSettings.json"));
        using JsonDocument metadata = JsonDocument.Parse(file);
        if (!metadata.RootElement.TryGetProperty("Version", out JsonElement value) ||
            value.ValueKind != JsonValueKind.String || value.GetString() != version)
        {
            throw new InvalidDataException("The local Apple SDK does not advertise the approved version.");
        }
    }

    internal static ImmutableArray<ProvisioningContribution> Contributions(string root) =>
    [
        new(ProvisioningContributionKind.SdkRoot, "platform", root),
        new(ProvisioningContributionKind.Variable, "SDKROOT", root)
    ];
}