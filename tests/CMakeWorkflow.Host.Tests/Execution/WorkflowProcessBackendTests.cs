using System.Diagnostics;
using CMakeWorkflow.Core.Processes;

namespace CMakeWorkflow.Host.Tests.Execution;

internal static class WorkflowProcessBackendTests
{
    public static async Task RunAsync(string root)
    {
        string outputDirectory = Directory.CreateDirectory(Path.Combine(root, "neutral-backend")).FullName;
        string stdoutPath = Path.Combine(outputDirectory, "stdout.bin");
        string stderrPath = Path.Combine(outputDirectory, "stderr.bin");
        ProcessStartInfo startInfo = new(Environment.ProcessPath
                                         ?? throw new InvalidOperationException("The .NET host path is unavailable."))
        {
            UseShellExecute = false,
            WorkingDirectory = outputDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string? argument in new[]
                 {
                     typeof(WorkflowProcessBackendTests).Assembly.Location,
                     "--workflow-process-worker", "inspect", Path.Combine(outputDirectory, "report.json"), "direct"
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        TimeSpan? duration = null;
        WorkflowProcessBackend.Outcome outcome;
        await using (FileStream stdout = File.Create(stdoutPath))
        await using (FileStream stderr = File.Create(stderrPath))
        {
            outcome = await WorkflowProcessBackend.RunAsync(
                new WorkflowProcessBackend.Specification(startInfo, stdout, stderr), null,
                elapsed => duration = elapsed, ct: CancellationToken.None);
        }

        if (outcome.StartError is not null || outcome.ExitCode != 0 || duration is null
            || duration <= TimeSpan.Zero)
        {
            throw new UnreachableException("Neutral process backend did not return a completed child result.");
        }

        if (await File.ReadAllTextAsync(stdoutPath) != "stdout:direct" + Environment.NewLine
            || await File.ReadAllTextAsync(stderrPath) != "stderr:direct" + Environment.NewLine)
        {
            throw new UnreachableException("Neutral process backend did not drain both prepared output streams.");
        }

        ProcessStartInfo missing = new(Path.Combine(outputDirectory, "missing executable"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        await using MemoryStream missingStdout = new();
        await using MemoryStream missingStderr = new();
        WorkflowProcessBackend.Outcome failed = await WorkflowProcessBackend.RunAsync(
            new WorkflowProcessBackend.Specification(missing, missingStdout, missingStderr),
            null, _ => throw new UnreachableException("Failed start reported a duration."), ct: CancellationToken.None);
        if (failed.ExitCode is not null ||
            failed.StartError is not System.ComponentModel.Win32Exception and not IOException)
        {
            throw new UnreachableException("Neutral backend did not return the original process-start failure.");
        }

        string exitedMarker = Path.Combine(outputDirectory, "quiet-child-exited");
        ProcessStartInfo quietStart = new(Environment.ProcessPath
                                          ?? throw new InvalidOperationException("The .NET host path is unavailable."))
        {
            UseShellExecute = false,
            WorkingDirectory = outputDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string? argument in new[]
                 {
                     typeof(WorkflowProcessBackendTests).Assembly.Location,
                     "--workflow-process-worker", "quiet-pid", exitedMarker
                 })
        {
            quietStart.ArgumentList.Add(argument);
        }

        await using QuietChildExitBarrier quietStdout = new(exitedMarker);
        await using MemoryStream quietStderr = new();
        TimeSpan? quietDuration = null;
        Task<WorkflowProcessBackend.Outcome> quietExecution = Task.Run(() => WorkflowProcessBackend.RunAsync(
            new WorkflowProcessBackend.Specification(quietStart, quietStdout, quietStderr),
            null, elapsed => quietDuration = elapsed, ct: CancellationToken.None));
        WorkflowProcessBackend.Outcome quietOutcome = await quietExecution.WaitAsync(TimeSpan.FromSeconds(10));
        if (quietOutcome.StartError is not null || quietOutcome.ExitCode != 0 || quietDuration is null
            || quietStdout.Length != 0 || quietStderr.Length != 0)
        {
            throw new UnreachableException("Immediate empty child did not complete both redirected pumps cleanly.");
        }

        ProcessStartInfo resourceStart = new(Environment.ProcessPath
                                             ?? throw new InvalidOperationException(
                                                 "The .NET host path is unavailable."))
        {
            UseShellExecute = false,
            WorkingDirectory = outputDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        resourceStart.ArgumentList.Add(typeof(WorkflowProcessBackendTests).Assembly.Location);
        resourceStart.ArgumentList.Add("--workflow-process-worker");
        resourceStart.ArgumentList.Add(OperatingSystem.IsLinux() ? "resource-parent" : "resource-burn");
        await using MemoryStream resourceOut = new();
        await using MemoryStream resourceErr = new();
        WorkflowProcessBackend.Outcome resourceOutcome = await WorkflowProcessBackend.RunAsync(
            new(resourceStart, resourceOut, resourceErr), null, _ => { }, CancellationToken.None);
        if (resourceOutcome.ExitCode != 0 || resourceOutcome.Resources is not
            { SchemaVersion: 1, Samples: > 1, PeakRssBytes: > 32 * 1024 * 1024, CpuSeconds: > 0 })
        {
            throw new UnreachableException("Resource sampler missed the allocated memory or child CPU work.");
        }

        if (OperatingSystem.IsLinux() && resourceOutcome.Resources.Scope != "visible-process-tree")
        {
            throw new UnreachableException("Linux resource observations lost descendant attribution.");
        }

        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add(typeof(WorkflowProcessBackendTests).Assembly.Location);
        startInfo.ArgumentList.Add("--workflow-process-worker");
        startInfo.ArgumentList.Add("echo-input");
        byte[] payload = new byte[512 * 1024];
        System.Security.Cryptography.RandomNumberGenerator.Fill(payload);
        await using MemoryStream echoed = new();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        WorkflowProcessBackend.Outcome echo = await WorkflowProcessBackend.RunAsync(
            new(startInfo, echoed, Stream.Null) { StandardInput = payload }, null, _ => { }, deadline.Token);
        if (echo.ExitCode != 0 || !echoed.ToArray().AsSpan().SequenceEqual(payload))
        {
            throw new UnreachableException("Supervised stdin round trip failed.");
        }

        await VerifySamplingExitOwnershipAsync(outputDirectory);
        Console.WriteLine("Neutral workflow process backend direct checks passed.");
    }

    private static async Task VerifySamplingExitOwnershipAsync(string workingDirectory)
    {
        // Vary short child lifetimes around the 50-ms sampling period. Exact
        // nonzero exit codes must survive concurrent resource observation.
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        ProcessResourceSampler wrongIdentity = new(Environment.ProcessId);
        await wrongIdentity.ObserveAsync("unrelated-birth-token", deadline.Token);
        if (wrongIdentity.Result is not null)
        {
            throw new UnreachableException("Resource observations must not attach to an unverified PID.");
        }

        for (int batch = 0; batch < 4; batch++)
        {
            Task[] children = [.. Enumerable.Range(batch * 4, 4)
                .Select(index => VerifySampledChildAsync(workingDirectory, index, deadline.Token))];
            await Task.WhenAll(children);
        }
        Console.WriteLine("16 concurrent-group sampled child exits retained exact lifecycle evidence.");
    }

    private static async Task VerifySampledChildAsync(string workingDirectory, int index, CancellationToken ct)
    {
        int exitCode = 17 + index;
        ProcessStartInfo start = new(Environment.ProcessPath ??
            throw new InvalidOperationException("The .NET host path is unavailable."))
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(WorkflowProcessBackendTests).Assembly.Location);
        start.ArgumentList.Add("--workflow-process-worker");
        start.ArgumentList.Add("sample-exit");
        start.ArgumentList.Add((45 + (index * 7)).ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        List<WorkflowProcessBackend.LifecycleObservation> observations = [];
        WorkflowProcessBackend.Outcome outcome = await WorkflowProcessBackend.RunAsync(
            new(start, Stream.Null, Stream.Null, Observe: observations.Add), null, _ => { }, ct);
        if (outcome.StartError is not null || outcome.ExitCode != exitCode ||
            observations.Count(e => e.Stage == WorkflowProcessBackend.LifecycleStage.CompletionObserved &&
                                    e.ExitCode == exitCode) != 1 ||
            observations.Any(e => e.Stage is WorkflowProcessBackend.LifecycleStage.TerminationRequested or
                WorkflowProcessBackend.LifecycleStage.OutcomeUnknown))
        {
            throw new UnreachableException("Resource sampling must not compete with the lifetime owner's exit evidence.");
        }
    }

    private sealed class QuietChildExitBarrier(string pidPath) : MemoryStream
    {
        public override bool CanWrite
        {
            get
            {
                Stopwatch timeout = Stopwatch.StartNew();
                while (timeout.Elapsed < TimeSpan.FromSeconds(8))
                {
                    if (File.Exists(pidPath) && int.TryParse(File.ReadAllText(pidPath), out int pid))
                    {
                        try
                        {
                            using Process child = Process.GetProcessById(pid);
                            if (child.HasExited)
                            {
                                return base.CanWrite;
                            }
                        }
                        catch (ArgumentException)
                        {
                            return base.CanWrite;
                        }
                    }

                    Thread.Sleep(10);
                }

                throw new TimeoutException("Quiet process did not exit before stdout pump setup.");
            }
        }
    }
}