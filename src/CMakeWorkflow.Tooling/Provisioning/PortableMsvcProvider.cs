using System.Collections.Immutable;

namespace CMakeWorkflow.Tooling.Provisioning;

/// <summary>Registers a reviewed local MSVC toolset ZIP with an explicit Windows SDK dependency.</summary>
public static class PortableMsvcProvider
{
    internal const string Component = "portable-msvc";
    private const string Provider = "local-portable-msvc";

    public static (IProvisioningProvider Provider, ProvisioningCandidate Candidate) Register(
        VerifiedLocalNativeBundle bundle, ProvisioningRequirement windowsSdk)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(windowsSdk);
        return bundle.Register(Component, Provider, new(Tools.ToolPlatform.Windows, "x64"),
            new("windows", "x64", "msvc") { Triple = "x86_64-pc-windows-msvc" }, [windowsSdk]);
    }

    private static string Bin(string root) => Path.Combine(root, "bin", "Hostx64", "x64");

    internal static void VerifyLayout(string root)
    {
        string bin = Bin(root);
        if (!WindowsNativeToolchainProvider.HasRuntime(root) || !File.Exists(Path.Combine(bin, "cl.exe")) ||
            !File.Exists(Path.Combine(bin, "link.exe")) || !File.Exists(Path.Combine(bin, "lib.exe")))
        {
            throw new InvalidDataException(
                "The portable MSVC ZIP requires an x64 compiler, linker, librarian, STL and CRT.");
        }
    }

    internal static ImmutableArray<ProvisioningContribution> Contributions(string root) =>
    [
        new(ProvisioningContributionKind.Compiler, "c", Path.Combine(Bin(root), "cl.exe")),
        new(ProvisioningContributionKind.Compiler, "c++", Path.Combine(Bin(root), "cl.exe")),
        new(ProvisioningContributionKind.Linker, "platform", Path.Combine(Bin(root), "link.exe")),
        new(ProvisioningContributionKind.PlatformMetadata, "ar", Path.Combine(Bin(root), "lib.exe")),
        new(ProvisioningContributionKind.ExecutablePath, Component, Bin(root)),
        new(ProvisioningContributionKind.IncludePath, "msvc", Path.Combine(root, "include")),
        new(ProvisioningContributionKind.LibraryPath, "msvc", Path.Combine(root, "lib", "x64"))
    ];
}