using System.Diagnostics.Metrics;
using CMakeWorkflow.Contracts.Workflows;
using System.Threading.RateLimiting;

namespace CMakeWorkflow.Host.Workflows;

/// <summary>Opt-in cooperative reservation policy for one persistent Host process.</summary>
/// <remarks>Permits are reservations, not OS CPU enforcement. No ledger state is owned here.</remarks>
internal sealed record HostResourceOptions(int CpuBudget, int BuildParallelism, int QueuePermits);

/// <summary>Weighted FIFO admission over an existing ConcurrencyLimiter.</summary>
internal sealed class HostResourceGovernor : IDisposable
{
    private readonly ConcurrencyLimiter limiter;
    private readonly HostResourceOptions options;
    private readonly Meter meter;

    internal HostResourceGovernor(HostResourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.CpuBudget);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BuildParallelism);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BuildParallelism, options.CpuBudget);
        ArgumentOutOfRangeException.ThrowIfNegative(options.QueuePermits);
        this.options = options;
        limiter = new(new ConcurrencyLimiterOptions
        {
            PermitLimit = options.CpuBudget,
            QueueLimit = options.QueuePermits,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
        meter = new Meter("CMakeWorkflow.Host");
        _ = meter.CreateObservableGauge("cmwf.host.cpu.capacity", () => options.CpuBudget, unit: "{permit}");
        _ = meter.CreateObservableGauge("cmwf.host.cpu.available", () => Snapshot().AvailablePermits, unit: "{permit}");
        _ = meter.CreateObservableGauge("cmwf.host.cpu.queued", () => Snapshot().QueuedPermits, unit: "{permit}");
        _ = meter.CreateObservableCounter("cmwf.host.leases.acquired", () => Snapshot().SuccessfulLeases,
            unit: "{lease}");
        _ = meter.CreateObservableCounter("cmwf.host.leases.failed", () => Snapshot().FailedLeases, unit: "{lease}");
    }

    internal int BuildParallelism => options.BuildParallelism;

    internal int Demand(int jobs, bool exclusive)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jobs);
        int perNode = exclusive ? 1 : options.BuildParallelism;
        return jobs > options.CpuBudget / perNode
            ? throw new InvalidOperationException("host_resource_demand_exceeds_budget")
            : exclusive
                ? options.CpuBudget
                : jobs * perNode;
    }

    internal Task<RateLimitLease> AcquireAsync(int permits, CancellationToken ct) =>
        limiter.AcquireAsync(permits, ct).AsTask();

    internal HostResourceSnapshot Snapshot()
    {
        RateLimiterStatistics statistics = limiter.GetStatistics()
                                           ?? throw new InvalidOperationException(
                                               "Host limiter statistics unavailable.");
        return new(options.CpuBudget, options.BuildParallelism, options.QueuePermits,
            statistics.CurrentAvailablePermits, statistics.CurrentQueuedCount,
            statistics.TotalSuccessfulLeases, statistics.TotalFailedLeases);
    }

    public void Dispose()
    {
        meter.Dispose();
        limiter.Dispose();
    }
}