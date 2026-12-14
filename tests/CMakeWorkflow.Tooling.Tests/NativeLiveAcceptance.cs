using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Tests;

internal static class NativeLiveAcceptance
{
    internal static Task<int> RunAsync(string rid, string? approvedSha256, CancellationToken ct) =>
        RunAsync(rid, approvedSha256, installManaged: false, ct);

    internal static async Task<int> RunWithManagedToolsAsync(string rid, CancellationToken ct)
    {
        const string storeVariable = "CMAKEWORKFLOW_TOOL_STORE";
        const string resourcesVariable = "CMAKEWORKFLOW_PROVISIONING_RESOURCES";
        string? previousStore = System.Environment.GetEnvironmentVariable(storeVariable);
        string? previousResources = System.Environment.GetEnvironmentVariable(resourcesVariable);
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cmwf-native-acceptance-");
        try
        {
            System.Environment.SetEnvironmentVariable(storeVariable, Path.Combine(scratch.FullName, "store"));
            System.Environment.SetEnvironmentVariable(resourcesVariable, Path.Combine(scratch.FullName, "resources"));
            return await RunAsync(rid, null, installManaged: true, ct);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(storeVariable, previousStore);
            System.Environment.SetEnvironmentVariable(resourcesVariable, previousResources);
            scratch.Delete(recursive: true);
        }
    }

    private static async Task<int> RunAsync(string rid, string? approvedSha256, bool installManaged,
        CancellationToken ct)
    {
        (ToolPlatform platform, string architecture, Guid operation) = rid switch
        {
            "win-x64" => (ToolPlatform.Windows, "x64", new Guid("2b8b2700-eb55-4a5c-bf70-6c674ad27473")),
            "win-x64-managed-sdk" => (ToolPlatform.Windows, "x64", new Guid("b4048f4a-ab04-4538-a6d5-0d5d738cb027")),
            "osx-arm64" => (ToolPlatform.MacOS, "arm64", new Guid("8a31ed46-98bf-4f4a-a45a-04baf36826d7")),
            "osx-x64" => (ToolPlatform.MacOS, "x64", new Guid("c00eaa69-4939-424d-a048-e13e564d5127")),
            _ => throw new ArgumentException("Expected win-x64, win-x64-managed-sdk, osx-arm64 or osx-x64.",
                nameof(rid))
        };
        if (new SystemToolingRuntime().Platform != platform ||
            ManagedComponentCatalog.ArchitectureName(RuntimeInformation.ProcessArchitecture) != architecture ||
            ManagedComponentCatalog.ArchitectureName(RuntimeInformation.OSArchitecture) != architecture)
        {
            await Console.Error.WriteLineAsync($"Required acceptance host unavailable: {rid}.");
            return 77;
        }

        bool windows = platform == ToolPlatform.Windows;
        ProvisioningTarget target = windows
            ? new("windows", "x64", "msvc") { Triple = "x86_64-pc-windows-msvc" }
            : new("macos", architecture, "darwin")
            { Triple = architecture == "arm64" ? "arm64-apple-darwin" : "x86_64-apple-darwin" };
        bool managedSdk = rid == "win-x64-managed-sdk";
        NativeCompiler compiler =
            windows ? managedSdk ? NativeCompiler.ClangCl : NativeCompiler.Msvc : NativeCompiler.AppleClang;
        NativeToolchainOptions options = new(operation, target, compiler,
            SdkPolicy: managedSdk ? NativeSdkPolicy.ManagedOnly : NativeSdkPolicy.SystemOnly,
            IncludeManagedBuildTools: true, UseManagedCompiler: managedSdk);
        NativeToolchainProvisioning provisioning = await NativeToolchainProvisioning.DiscoverAsync(options, ct);
        ProvisioningPlan plan = await provisioning.PlanAsync(ct);
        Console.WriteLine(JsonSerializer.Serialize(plan, ProvisioningJson.Default.ProvisioningPlan));
        if (plan.Entries.Any(entry => entry.Action is not null))
        {
            string approval = ProvisioningEngine.ApprovalSha256(plan);
            await Console.Error.WriteLineAsync($"Acceptance plan SHA-256: {approval}");
            string? applyApproval = installManaged ? approval : approvedSha256;
            if (applyApproval is null ||
                plan.Entries.Any(entry => entry.Action is not null && !AllowedArchive(entry, managedSdk)))
            {
                return 2;
            }

            ProvisioningResult result = await provisioning.ApplyAsync(plan, applyApproval, ct);
            if (result.Binding is null)
            {
                Console.WriteLine(JsonSerializer.Serialize(result, ProvisioningJson.Default.ProvisioningResult));
                return 2;
            }
        }

        (_, NativeToolchainVerification verification) = await provisioning.VerifyInstalledAsync(ct);
        Console.WriteLine(JsonSerializer.Serialize(verification,
            NativeToolchainJson.Default.NativeToolchainVerification));
        if (!verification.Ready || !installManaged)
        {
            return verification.Ready ? 0 : 2;
        }

        NativeToolchainLockReceipt receipt = await provisioning.PublishLockAsync(ct);
        for (int sample = 1; sample <= 3; sample++)
        {
            long start = Stopwatch.GetTimestamp();
            _ = await NativeToolchainProvisioning.BindLockAsync(receipt.ExecutionLockSha256, ct);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"lock-reverification {rid} sample={sample} elapsed_ms={elapsed.TotalMilliseconds:F2}"));
        }

        return 0;
    }

    private static bool AllowedArchive(ProvisioningPlanEntry entry, bool managedSdk) =>
        entry.Action is { Mechanism: ProvisioningMechanism.ManagedArchive } &&
        (entry.Candidate.Provider.Value switch
        {
            "managed-release" => entry.Candidate.Component.Value is "cmake" or "ninja" ||
                                 (managedSdk && entry.Candidate.Component.Value == "llvm"),
            "windows-sdk-nuget" => managedSdk &&
                                   entry.Candidate.Component.Value is "windows-sdk" or "windows-sdk-headers",
            _ => false
        });
}