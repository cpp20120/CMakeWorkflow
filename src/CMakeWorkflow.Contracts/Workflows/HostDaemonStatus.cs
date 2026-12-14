namespace CMakeWorkflow.Contracts.Workflows;

/// <summary>Versioned, read-only Host-local observation request.</summary>
public sealed record HostStatusRequest(int SchemaVersion = 1);

/// <summary>Transient Host observation; not durable dispatch or quiescence evidence.</summary>
/// <remarks>Operations are sorted by identity, not FIFO position. Resource statistics and operation entries
/// are independently sampled; concurrent transitions can be observed at different instants.</remarks>
public sealed record HostDaemonStatus(
    int SchemaVersion,
    int ProcessId,
    DateTimeOffset ObservedAt,
    bool ShuttingDown,
    HostResourceSnapshot? Resources,
    IReadOnlyList<HostScheduledOperation> Operations);

/// <summary>Weighted cooperative permit statistics, not OS CPU utilization.</summary>
public sealed record HostResourceSnapshot(
    int CpuBudget,
    int BuildParallelism,
    int QueuePermitLimit,
    long AvailablePermits,
    long QueuedPermits,
    long SuccessfulLeases,
    long FailedLeases);

/// <summary>A registered operation on this Host. Waiting may include a granted but not yet executing lease.</summary>
public sealed record HostScheduledOperation(
    string WorkspaceId,
    string OperationId,
    string Domain,
    int RequestedPermits,
    string State);