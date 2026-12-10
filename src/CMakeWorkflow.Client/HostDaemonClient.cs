using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Client;

public sealed partial class CMakeWorkflowClient
{
    /// <summary>Reads this Host's transient status; requires the negotiated host/status capability.</summary>
    public async Task<HostDaemonStatus> GetHostStatusAsync(CancellationToken ct = default)
    {
        RequireCapability("host/status");
        HostDaemonStatus result = await Proxy.HostStatusAsync(new(1), ct);
        return result.SchemaVersion == 1 ? result : throw new InvalidDataException("Unsupported Host status schema.");
    }
}
