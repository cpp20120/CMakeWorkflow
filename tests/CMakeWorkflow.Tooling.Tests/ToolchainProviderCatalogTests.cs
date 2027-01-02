using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Tooling.Tests;

internal static class ToolchainProviderCatalogTests
{
    internal static async Task RunAsync()
    {
        ProbeProfile probe = new("extension.probe");
        WorkflowToolchainProvider catalog = new([probe]);
        WorkflowToolchainBinding binding = new(EnvironmentProfileId: probe.ProfileId, Generator: "Ninja");
        WorkflowToolchainRuntime runtime = await catalog.ResolveAsync(binding, CancellationToken.None);
        Check(probe.Calls == 1 && runtime.EnvironmentProfileId == probe.ProfileId && runtime.Compiler == "probe-cxx",
            "registered toolchain profile selected by immutable binding");
        try
        {
            _ = new WorkflowToolchainProvider([probe, new ProbeProfile(probe.ProfileId)]);
            throw new InvalidOperationException("Duplicate toolchain provider accepted.");
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith("Duplicate toolchain profile", StringComparison.Ordinal))
        {
        }

        try
        {
            _ = new WorkflowToolchainProvider([new ProbeProfile("linux-managed-clang")]);
            throw new InvalidOperationException("Built-in toolchain profile override accepted.");
        }
        catch (ArgumentException)
        {
        }

        try
        {
            _ = await catalog.ResolveAsync(binding with { EnvironmentLockSha256 = new string('a', 64) }, CancellationToken.None);
            throw new InvalidOperationException("Extension reinterpreted the existing managed toolchain lock.");
        }
        catch (InvalidOperationException error) when (error.Message == "Linux environment and vcpkg digests require linux-managed-clang.")
        {
        }

        try
        {
            ProbeProfile wrong = new("extension.wrong", "extension.unbound");
            _ = await new WorkflowToolchainProvider([wrong]).ResolveAsync(binding with { EnvironmentProfileId = wrong.ProfileId },
                CancellationToken.None);
            throw new InvalidOperationException("Mismatched extension toolchain identity accepted.");
        }
        catch (InvalidDataException error) when (error.Message == "Extension toolchain returned a different profile identity.")
        {
        }

        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        try
        {
            _ = await catalog.ResolveAsync(binding, canceled.Token);
            throw new InvalidOperationException("Canceled extension toolchain resolution succeeded.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
        }

        Check(probe.Calls == 1, "lock policy and cancellation precede provider work");
        await Console.Out.WriteLineAsync("PASS registered toolchain profile, duplicate/override rejection, lock/cancellation policy.");
    }

    private sealed class ProbeProfile(string id, string? reportedId = null) : IWorkflowToolchainProfileProvider
    {
        public string ProfileId => id;
        internal int Calls { get; private set; }

        public Task<WorkflowToolchainRuntime> ResolveAsync(WorkflowToolchainBinding binding, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(new WorkflowToolchainRuntime("probe-cmake", "probe-ninja", "probe-cxx", null,
                reportedId ?? binding.EnvironmentProfileId, binding.Generator, "probe-fingerprint", new Dictionary<string, string>()));
        }
    }

    private static void Check(bool success, string description)
    {
        if (!success)
        {
            throw new InvalidOperationException(description);
        }
    }
}
