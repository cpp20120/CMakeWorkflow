using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Backends;
using CMakeWorkflow.Profiling.Analysis;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Workflows;

public sealed class ProfileWorkflowExecutor(
    IProfileProcess? process = null,
    bool recordNativeEvidence = false,
    bool recordNativeAnalysis = false) : IWorkflowOperationExecutor
{
    private readonly IProfileProcess process = process ?? new ProfileProcess();

    public bool Supports(string kind) => kind == "profile";

    public async Task<WorkflowOperationResult> ExecuteAsync(
        WorkflowOperationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Supports(request.Kind))
        {
            throw new ArgumentException($"Unsupported operation: {request.Kind}");
        }

        string backendName = request.Options.GetValueOrDefault("backend", "auto");
        string mode = request.Options.GetValueOrDefault("mode", "cpu");
        TimeSpan timeout = TimeSpan.FromSeconds(double.TryParse(
            request.Options.GetValueOrDefault("captureTimeoutSeconds"), out double seconds) && seconds > 0
            ? seconds
            : 300);
        IProfilerBackend backend = SelectBackend(backendName);
        if (!backend.Capabilities.Modes.Contains(mode))
        {
            throw new InvalidOperationException(
                $"Backend {backend.Capabilities.Backend} does not support mode {mode}.");
        }

        ProfileCapabilities capabilities = backend is WindowsEtwBackend etw ? etw.ForMode(mode) : backend.Capabilities;
        if (request.RequiredProfiler is { } required
            && (required.Backend != backend.Capabilities.Backend || required.Mode != mode
                                                                 || (required.EventSource is { } eventSource &&
                                                                     eventSource != capabilities.EventSource)))
        {
            throw new InvalidOperationException("Required profiler capabilities are unavailable on this host.");
        }

        if (request.CpuSet is not null &&
            (backend.Capabilities.Backend != "perf" || request.CpuAffinityLauncher is null))
        {
            throw new InvalidOperationException(
                "Required CPU affinity cannot be guaranteed for this profiler backend.");
        }

        ProfileRequest captureRequest = new(request.Executable, request.Arguments,
            request.WorkingDirectory, request.Environment, request.OutputDirectory,
            request.NodeId, mode, timeout, request.CpuSet, request.CpuAffinityLauncher,
            request.Options.GetValueOrDefault("memoryStallEvent"),
            request.Options.GetValueOrDefault("pmcEvents"),
            request.Options.TryGetValue("pmcInterval", out string? interval)
                ? int.Parse(interval, System.Globalization.CultureInfo.InvariantCulture)
                : 65536);
        if (captureRequest.MemoryStallEvent is not null &&
            (backend.Capabilities.Backend is not ("perf" or "etw") || mode != "counters"))
        {
            throw new ArgumentException("memoryStallEvent requires perf or ETW counters mode.");
        }

        if ((captureRequest.PmcEvents is not null || request.Options.ContainsKey("pmcInterval"))
            && (backend.Capabilities.Backend != "etw" || mode != "counters"))
        {
            throw new ArgumentException("PMC options require ETW counters mode.");
        }

        ProfileSession session = new(request.OutputDirectory, request.NodeId);
        await session.StartAsync(capabilities, captureRequest, cancellationToken);
        try
        {
            ProfileResult result = await backend.CaptureAsync(captureRequest, cancellationToken);
            WorkflowProfileEvidence? evidence = recordNativeEvidence
                ? await session.CompleteWithEvidenceAsync(result, captureRequest, cancellationToken)
                : null;
            if (!recordNativeEvidence)
            {
                await session.CompleteAsync(result, cancellationToken);
            }

            if (recordNativeAnalysis && evidence is not null)
            {
                WorkflowProfileAnalysis analysis;
                try
                {
                    analysis = await ProfileAnalyzer.CaptureMeasurementsAsync(evidence, request.OutputDirectory,
                        cancellationToken);
                    if (analysis.Measurements.Count > 4096)
                    {
                        analysis = new("unavailable", []);
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException
                                                  or UnauthorizedAccessException
                                                  or System.Xml.XmlException or NotSupportedException
                                                  or InvalidOperationException)
                {
                    analysis = new("unavailable", []);
                }

                evidence = evidence with { Analysis = analysis };
            }

            return new WorkflowOperationResult(result.ExitCode,
                result.CaptureStatus, new Dictionary<string, string>
                {
                    ["backend"] = result.Backend,
                    ["rawTrace"] = Path.GetRelativePath(request.OutputDirectory, result.RawTrace),
                    ["eventSource"] = result.Capabilities.EventSource
                })
            {
                Profile = evidence
            };
        }
        catch (Exception error)
        {
            await session.FailAsync(error, CancellationToken.None);
            throw;
        }
    }

    private IProfilerBackend SelectBackend(string name) => name switch
    {
        "auto" when OperatingSystem.IsLinux() => new LinuxPerfBackend(process),
        "auto" when OperatingSystem.IsWindows() => new WindowsEtwBackend(process),
        "auto" when OperatingSystem.IsMacOS() => new MacInstrumentsBackend(process),
        "perf" when OperatingSystem.IsLinux() => new LinuxPerfBackend(process),
        "lttng" when OperatingSystem.IsLinux() => new LttngBackend(process),
        "perfetto" when OperatingSystem.IsLinux() => new PerfettoBackend(process),
        "etw" when OperatingSystem.IsWindows() => new WindowsEtwBackend(process),
        "instruments" when OperatingSystem.IsMacOS() => new MacInstrumentsBackend(process),
        _ => throw new PlatformNotSupportedException($"Profiling backend '{name}' is not available on this host.")
    };
}