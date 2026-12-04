using System.Runtime.InteropServices;
using System.Text.Json;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Tests;

internal static class NativeLiveAcceptance
{
    internal static async Task<int> RunAsync(string rid, string? approvedSha256, CancellationToken ct)
    {
        (ToolPlatform platform, string architecture, Guid operation) = rid switch
        {
            "win-x64" => (ToolPlatform.Windows, "x64", new Guid("2b8b2700-eb55-4a5c-bf70-6c674ad27473")),
            "osx-arm64" => (ToolPlatform.MacOS, "arm64", new Guid("8a31ed46-98bf-4f4a-a45a-04baf36826d7")),
            "osx-x64" => (ToolPlatform.MacOS, "x64", new Guid("c00eaa69-4939-424d-a048-e13e564d5127")),
            _ => throw new ArgumentException("Expected win-x64, osx-arm64 or osx-x64.", nameof(rid))
        };
        if (new SystemToolingRuntime().Platform != platform ||
            ManagedComponentCatalog.ArchitectureName(RuntimeInformation.ProcessArchitecture) != architecture ||
            ManagedComponentCatalog.ArchitectureName(RuntimeInformation.OSArchitecture) != architecture)
        {
            await Console.Error.WriteLineAsync($"Required acceptance host unavailable: {rid}.");
            return 77;
        }

        bool windows = platform == ToolPlatform.Windows;
        ProvisioningTarget target = windows ? new("windows", "x64", "msvc") { Triple = "x86_64-pc-windows-msvc" } :
            new("macos", architecture, "darwin") { Triple = architecture == "arm64" ? "arm64-apple-darwin" : "x86_64-apple-darwin" };
        NativeToolchainOptions options = new(operation, target, windows ? NativeCompiler.Msvc : NativeCompiler.AppleClang,
            SdkPolicy: NativeSdkPolicy.SystemOnly, IncludeManagedBuildTools: true);
        NativeToolchainProvisioning provisioning = await NativeToolchainProvisioning.DiscoverAsync(options, ct);
        ProvisioningPlan plan = await provisioning.PlanAsync(ct);
        Console.WriteLine(JsonSerializer.Serialize(plan, ProvisioningJson.Default.ProvisioningPlan));
        if (plan.Entries.Any(entry => entry.Action is not null))
        {
            string approval = ProvisioningEngine.ApprovalSha256(plan);
            await Console.Error.WriteLineAsync($"Acceptance plan SHA-256: {approval}");
            if (approvedSha256 is null || plan.Entries.Any(entry => entry.Action is { Mechanism: not ProvisioningMechanism.ManagedArchive }))
            {
                return 2;
            }

            ProvisioningResult result = await provisioning.ApplyAsync(plan, approvedSha256, ct);
            if (result.Binding is null)
            {
                Console.WriteLine(JsonSerializer.Serialize(result, ProvisioningJson.Default.ProvisioningResult));
                return 2;
            }
        }

        (_, NativeToolchainVerification verification) = await provisioning.VerifyInstalledAsync(ct);
        Console.WriteLine(JsonSerializer.Serialize(verification, NativeToolchainJson.Default.NativeToolchainVerification));
        return verification.Ready ? 0 : 2;
    }
}
