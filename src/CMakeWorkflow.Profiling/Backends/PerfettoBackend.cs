using System.Diagnostics;
using System.Globalization;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Backends;

internal sealed class PerfettoBackend(IProfileProcess process) : IProfilerBackend
{
    internal static string InstalledTracebox => Path.Combine(AppContext.BaseDirectory, "perfetto", "tracebox");
    private static readonly string[] TraceFsRoots = ["/sys/kernel/tracing", "/sys/kernel/debug/tracing"];

    private static readonly string[] Events =
    [
        "sched/sched_switch", "sched/sched_waking", "sched/sched_wakeup_new", "sched/sched_process_exit",
        "sched/sched_process_free", "task/task_newtask", "task/task_rename"
    ];

    public ProfileCapabilities Capabilities { get; } = new("perfetto", ["scheduler"],
        "Perfetto linux.ftrace and linux.process_stats", "recorder-starts-before-target",
        "tracebox acknowledges data source startup before target launch",
        "system-wide recording; direct target PID when exactly one recorded UPID matches", [".pftrace"]);

    public async Task<ProfileResult> CaptureAsync(ProfileRequest request, CancellationToken cancellationToken)
    {
        string tracebox = InstalledTracebox;
        if (!File.Exists(tracebox))
        {
            throw new InvalidOperationException(
                "Perfetto capture requires tracebox v53.0 beside the CLI or Host in perfetto/.");
        }

        CommandResult version = await process.RunAsync(tracebox, ["--version"], request.WorkingDirectory,
            TimeSpan.FromSeconds(10), null, cancellationToken);
        ProfileEnvironment.RequireSuccess(version, "tracebox version");
        if (!(version.Stdout ?? version.Output).StartsWith("Perfetto v53.0-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Perfetto capture requires tracebox v53.0.");
        }

        RequireTraceFs();
        string folder = Path.GetFullPath(Path.Combine(request.OutputDirectory, "traces", "raw"));
        _ = Directory.CreateDirectory(folder);
        string trace = Path.Combine(folder, request.CaptureId + ".pftrace");
        string config = Path.Combine(folder, request.CaptureId + ".perfetto.pbtxt");
        await File.WriteAllTextAsync(config, Configuration(request.Timeout), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset began = DateTimeOffset.UtcNow;
        using Process recorder = StartRecorder(tracebox, config, trace, request.WorkingDirectory);
        Task<string> diagnostics = recorder.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await WaitForStartAsync(recorder.StandardOutput.BaseStream, cancellationToken);
            DateTimeOffset targetStart = DateTimeOffset.UtcNow;
            CommandResult target = await process.RunAsync(request.Executable, request.Arguments,
                request.WorkingDirectory,
                request.Timeout, ProfileEnvironment.Copy(request.Environment), cancellationToken);
            DateTimeOffset targetFinish = DateTimeOffset.UtcNow;
            await StopAsync(recorder, request.WorkingDirectory);
            string log = await diagnostics;
            return recorder.ExitCode == 0 && File.Exists(trace) && new FileInfo(trace).Length > 0
                ? new("perfetto", request.Mode, target.ExitCode, trace, began, DateTimeOffset.UtcNow,
                    target.TimedOut ? "targetTimedOut" : "complete", Capabilities, target.Output + log,
                    target.ProcessId,
                    targetStart, targetFinish)
                : throw new IOException("tracebox did not finalize a Perfetto trace: " + log);
        }
        finally
        {
            if (!recorder.HasExited)
            {
                recorder.Kill(entireProcessTree: true);
                await recorder.WaitForExitAsync(CancellationToken.None);
            }

            _ = await diagnostics;
        }
    }

    private static void RequireTraceFs()
    {
        string? root = TraceFsRoots
            .FirstOrDefault(path => File.Exists(Path.Combine(path, "events", "sched", "sched_switch", "format")));
        if (root is null || Events.Any(name => !File.Exists(Path.Combine(root, "events", name, "format"))))
        {
            throw new InvalidOperationException(
                "Perfetto scheduler capture requires readable tracefs scheduler and task providers.");
        }

        using FileStream control = File.Open(Path.Combine(root, "tracing_on"), FileMode.Open, FileAccess.Write,
            FileShare.ReadWrite);
    }

    internal static async Task WaitForStartAsync(Stream status, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        byte[] response = new byte[1];
        if (await status.ReadAsync(response, deadline.Token) != 1 || response[0] != 0)
        {
            throw new IOException("tracebox did not acknowledge Perfetto data source startup.");
        }
    }

    private static Process StartRecorder(string tracebox, string config, string trace, string directory)
    {
        ProcessStartInfo start = new(tracebox)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[] { "--notify-fd", "1", "--txt", "-c", config, "-o", trace })
        {
            start.ArgumentList.Add(argument);
        }

        return Process.Start(start) ?? throw new IOException("Could not start tracebox.");
    }

    private async Task StopAsync(Process recorder, string directory)
    {
        if (recorder.HasExited)
        {
            throw new IOException("tracebox exited before workload capture stopped.");
        }

        CommandResult stop = await process.RunAsync("/usr/bin/kill",
            ["-TERM", recorder.Id.ToString(CultureInfo.InvariantCulture)],
            directory, TimeSpan.FromSeconds(5), null, CancellationToken.None);
        ProfileEnvironment.RequireSuccess(stop, "signal tracebox to flush");
        using CancellationTokenSource flush = new(TimeSpan.FromSeconds(30));
        await recorder.WaitForExitAsync(flush.Token);
    }

    private static string Configuration(TimeSpan timeout)
    {
        string events = string.Join('\n', Events.Select(name => $"    ftrace_events: \"{name}\""));
        return FormattableString.Invariant($$"""
                                             duration_ms: {{(long)timeout.TotalMilliseconds + 60_000}}
                                             buffers { size_kb: 65536 fill_policy: DISCARD }
                                             data_sources {
                                               config { name: "linux.ftrace"
                                                 ftrace_config {
                                             {{events}}
                                                 }
                                               }
                                             }
                                             data_sources { config { name: "linux.process_stats"
                                               process_stats_config { scan_all_processes_on_start: true }
                                             } }
                                             """);
    }
}