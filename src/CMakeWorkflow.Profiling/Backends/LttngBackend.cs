using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Backends;

internal sealed class LttngBackend(IProfileProcess process) : IProfilerBackend
{
    private static readonly string[] Events =
    [
        "sched_switch", "sched_wakeup", "sched_wakeup_new", "sched_process_fork", "sched_process_exit",
        "sched_process_exec"
    ];

    public ProfileCapabilities Capabilities { get; } = new("lttng", ["scheduler"],
        "LTTng kernel scheduler tracepoints", "recorder-starts-before-target",
        "lttng start completes before target launch",
        "system-wide recording; direct target PID when exactly one observed process generation matches", ["ctf"]);

    public async Task<ProfileResult> CaptureAsync(ProfileRequest request, CancellationToken cancellationToken)
    {
        string trace =
            Path.GetFullPath(Path.Combine(request.OutputDirectory, "traces", "raw", request.CaptureId + ".ctf"));
        string session = "cmwf-" + Guid.NewGuid().ToString("N");
        DateTimeOffset began = DateTimeOffset.UtcNow;
        CommandResult discovery = await RunAsync(["list", "--kernel"], cancellationToken);
        ProfileEnvironment.RequireSuccess(discovery, "LTTng kernel session daemon and event discovery");
        if (Events.Any(name => !discovery.Output.Contains(name + " ", StringComparison.Ordinal)
                               && !discovery.Output.Contains(name + "\t", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The LTTng kernel session daemon does not expose all required scheduler events.");
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(trace)!);
        try
        {
            await RequireAsync(["create", session, "--output", trace], "create", cancellationToken);
            await RequireAsync(["enable-event", "--kernel", "--session", session, string.Join(',', Events)],
                "enable scheduler events", cancellationToken);
            await RequireAsync(["add-context", "--kernel", "--session", session, "--type", "pid", "--type", "tid"],
                "enable Linux process and thread identities", cancellationToken);
            await RequireAsync(["start", session], "start", cancellationToken);
            DateTimeOffset targetStart = DateTimeOffset.UtcNow;
            CommandResult target = await process.RunAsync(request.Executable, request.Arguments,
                request.WorkingDirectory, request.Timeout, ProfileEnvironment.Copy(request.Environment),
                cancellationToken);
            DateTimeOffset targetFinish = DateTimeOffset.UtcNow;
            // Destroy flushes and finalizes an active session. Use the private name even after a canceled create.
            await RequireAsync(["destroy", session], "destroy and flush", CancellationToken.None);
            return Directory.Exists(trace) &&
                   Directory.EnumerateFiles(trace, "metadata", SearchOption.AllDirectories).Any()
                ? new("lttng", request.Mode, target.ExitCode, trace, began, DateTimeOffset.UtcNow,
                    target.TimedOut ? "targetTimedOut" : "complete", Capabilities, target.Output, target.ProcessId,
                    targetStart, targetFinish)
                : throw new IOException("LTTng returned success without a CTF metadata stream.");
        }
        catch
        {
            _ = await RunAsync(["destroy", session], CancellationToken.None);
            throw;
        }

        Task<CommandResult> RunAsync(string[] args, CancellationToken ct) =>
            process.RunAsync("lttng", ["--no-sessiond", .. args], request.WorkingDirectory,
                TimeSpan.FromSeconds(30), null, ct);

        async Task RequireAsync(string[] args, string operation, CancellationToken ct) =>
            ProfileEnvironment.RequireSuccess(await RunAsync(args, ct), "LTTng " + operation);
    }
}