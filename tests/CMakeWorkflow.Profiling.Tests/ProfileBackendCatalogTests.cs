using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;
using CMakeWorkflow.Profiling.Workflows;

namespace CMakeWorkflow.Profiling.Tests;

internal static class ProfileBackendCatalogTests
{
    internal static async Task RunAsync()
    {
        ProbeBackend probe = new();
        ProfileBackendCatalog catalog = ProfileBackendCatalog.CreateDefault(new ProfileProcess(), [probe]);
        string defaultName = OperatingSystem.IsLinux() ? "perf" :
            OperatingSystem.IsWindows() ? "etw" : "instruments";
        Check(catalog.Resolve("auto").Capabilities.Backend == defaultName, "native default");
        Check(ReferenceEquals(catalog.Resolve("probe"), probe), "registered backend");
        try
        {
            _ = new ProfileBackendCatalog([probe, new ProbeBackend()], null);
            throw new InvalidOperationException("Duplicate backend IDs were accepted.");
        }
        catch (ArgumentException)
        {
        }

        try
        {
            _ = catalog.Resolve("nonexistent");
            throw new InvalidOperationException("Unknown backend was accepted.");
        }
        catch (PlatformNotSupportedException)
        {
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory("p17-profile-provider-");
        try
        {
            string executable = Path.Combine(temp.FullName, "fixture-executable");
            await File.WriteAllTextAsync(executable, "immutable fixture executable identity");
            WorkflowOperationRequest request = new("profile", executable, [], temp.FullName,
                new Dictionary<string, string>(), new Dictionary<string, string> { ["backend"] = "probe", ["mode"] = "cpu" },
                temp.FullName, "probe-capture");
            WorkflowOperationResult result = await ProfileWorkflowExecutor.Create(catalog, recordNativeEvidence: true)
                .ExecuteAsync(request, CancellationToken.None);
            Check(probe.Calls == 1 && result.ExitCode == 0 && result.Outputs["backend"] == "probe" &&
                result.Profile is { Backend: "probe", ExitCode: 0 }, "actual extension capture and typed evidence");

            using CancellationTokenSource canceled = new();
            await canceled.CancelAsync();
            try
            {
                _ = await ProfileWorkflowExecutor.Create(catalog).ExecuteAsync(request with { NodeId = "canceled" },
                    canceled.Token);
                throw new InvalidOperationException("Canceled capture succeeded.");
            }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested)
            {
            }

            Check(probe.Calls == 1, "cancellation before backend dispatch");
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        Console.WriteLine("PASS profile catalog default, extension, duplicate/unknown rejection and typed capture evidence");
    }

    private sealed class ProbeBackend : IProfilerBackend
    {
        public ProfileCapabilities Capabilities { get; } = new("probe", ["cpu"], "test-event",
            "test-launch", "test-start", "test-attribution", ["probe"]);
        internal int Calls { get; private set; }

        public async Task<ProfileResult> CaptureAsync(ProfileRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            string trace = Path.Combine(request.OutputDirectory, request.CaptureId + ".probe");
            DateTimeOffset started = DateTimeOffset.UtcNow;
            await File.WriteAllTextAsync(trace, "fixture trace", cancellationToken);
            return new("probe", request.Mode, 0, trace, started, DateTimeOffset.UtcNow, "complete",
                Capabilities, "");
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
