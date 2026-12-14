using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Host.Sessions;

public sealed partial class DoctorSession
{
    /// <summary>Reads transient scheduling observations without modifying a workspace or dispatching work.</summary>
    public Task<HostDaemonStatus> HostStatusAsync(HostStatusRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        return workspace is null
            ? throw new InvalidOperationException("not_initialized")
            : request.SchemaVersion != 1
                ? throw new ArgumentException("Unsupported Host status schema.")
                : Task.FromResult(durableExecutions?.GetStatus()
                                  ?? throw new InvalidOperationException("durable_execution_unavailable"));
    }
}