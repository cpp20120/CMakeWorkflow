using System.Diagnostics;
using System.Globalization;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Core.Processes;
using CMakeWorkflow.Profiling.Capture;
using CMakeWorkflow.Profiling.Workflows;

namespace CMakeWorkflow.Host.Execution;

internal static class DotNetNativeProfile
{
    internal static async Task<(WorkflowProcessBackend.Outcome Execution, DotNetNativeCapture Capture)> RunAsync(
        WorkflowProcessBackend.Specification supervised, WorkspaceReadPaths paths, string output, string log,
        int? timeoutSeconds, CancellationToken cancellationToken)
    {
        string backend = OperatingSystem.IsLinux() ? "perf" :
            OperatingSystem.IsWindows() ? "etw" :
            throw new PlatformNotSupportedException(
                "Typed .NET native profiling supports Linux perf and Windows ETW. This Host can still report supervised process resources.");
        ProcessStartInfo target = supervised.StartInfo;
        string directory =
            paths.Require(Path.Combine(output, Path.GetFileNameWithoutExtension(log) + ".native-profile"));
        SupervisedProfileProcess process = new(supervised);
        ProfileWorkflowExecutor profiler = new(process, recordNativeEvidence: true, recordNativeAnalysis: true);
        WorkflowOperationRequest request = new("profile", target.FileName, target.ArgumentList.ToArray(),
            target.WorkingDirectory, target.Environment.Where(item => item.Value is not null)
                .ToDictionary(item => item.Key, item => item.Value!, StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["backend"] = backend,
                ["mode"] = "cpu",
                ["captureTimeoutSeconds"] = (timeoutSeconds ?? 300).ToString(CultureInfo.InvariantCulture)
            }, directory, "capture");
        WorkflowOperationResult result;
        try
        {
            result = await profiler.ExecuteAsync(request, cancellationToken);
        }
        catch (InvalidOperationException failure) when (OperatingSystem.IsLinux())
        {
            // perf receives the target's stdout/stderr through the supervised streams. Its
            // diagnostics remain there, rather than being repeated in the durable error.
            throw new InvalidOperationException(
                "Linux perf could not capture native CPU evidence. Verify perf availability and kernel perf-event permissions, and inspect this node's stderr.",
                failure);
        }

        WorkflowProcessBackend.Outcome outcome = process.Outcome ??
                                                 throw new InvalidDataException(
                                                     "The native profiling backend did not supervise the admitted application launch.");
        WorkflowProfileEvidence evidence = result.Profile ??
                                           throw new InvalidDataException(
                                               "Native profiling returned no structured evidence.");
        string resources = OperatingSystem.IsLinux() ? "perf-launcher" : "direct-target";
        return (outcome, new DotNetNativeCapture(1, evidence, evidence.Analysis, resources));
    }

    private sealed class SupervisedProfileProcess(WorkflowProcessBackend.Specification process) : IProfileProcess
    {
        private readonly ProfileProcess tools = new();
        internal WorkflowProcessBackend.Outcome? Outcome { get; private set; }

        public async Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            string workingDirectory,
            TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment, CancellationToken cancellationToken)
        {
            if (environment is null)
            {
                // ETW recorder setup/cleanup does not own the application or its durable lifecycle.
                return await tools.RunAsync(executable, arguments, workingDirectory, timeout, null, cancellationToken);
            }

            if (Outcome is not null ||
                (!string.Equals(executable, process.StartInfo.FileName, StringComparison.Ordinal) &&
                !(OperatingSystem.IsLinux() && executable == "perf")))
            {
                throw new InvalidOperationException("The profiling backend supplied an unexpected application launch.");
            }

            ProcessStartInfo launch = new(executable)
            {
                UseShellExecute = false,
                WorkingDirectory = workingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            launch.Environment.Clear();
            foreach ((string key, string? value) in environment)
            {
                launch.Environment[key] = value;
            }

            foreach (string argument in arguments)
            {
                launch.ArgumentList.Add(argument);
            }

            int? pid = null;

            void Observe(WorkflowProcessBackend.LifecycleObservation observation)
            {
                if (observation.Stage == WorkflowProcessBackend.LifecycleStage.IdentityObserved)
                {
                    pid = observation.ProcessId;
                }

                process.Observe?.Invoke(observation);
            }

            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                WorkflowProcessBackend.Outcome outcome = await WorkflowProcessBackend.RunAsync(process with
                {
                    StartInfo = launch,
                    Observe = Observe
                }, null, _ => { }, deadline.Token);
                Outcome = outcome;
                return new(outcome.ExitCode ?? 1, string.Empty, false, pid);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Outcome = new(null, new TimeoutException("The native profile capture deadline expired."));
                return new(1, string.Empty, true, pid);
            }
        }
    }
}