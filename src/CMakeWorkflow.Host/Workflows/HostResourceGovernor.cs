using System.Diagnostics.Metrics;
using System.Globalization;
using CMakeWorkflow.Contracts.Workflows;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace CMakeWorkflow.Host.Workflows;

/// <summary>Opt-in cooperative reservation policy for one persistent Host process.</summary>
/// <remarks>Permits are reservations, not OS CPU enforcement. No ledger state is owned here.</remarks>
internal sealed record HostResourceOptions(int CpuBudget, int BuildParallelism, int QueuePermits)
{
    internal static HostResourceOptions? Read(IConfiguration configuration)
    {
        string? budget = configuration["CPU_BUDGET"];
        if (budget is null)
        {
            return configuration["BUILD_PARALLELISM"] is not null || configuration["QUEUE_PERMITS"] is not null
                ? throw new ArgumentException("CMAKEWORKFLOW_HOST_CPU_BUDGET is required to configure resource governance.")
                : null;
        }

        int capacity = Parse(budget, "CPU_BUDGET", 1, 65536);
        int parallelism = Parse(configuration["BUILD_PARALLELISM"] ?? "1", "BUILD_PARALLELISM", 1, capacity);
        int queue = Parse(configuration["QUEUE_PERMITS"] ?? "256", "QUEUE_PERMITS", 0, 1048576);
        return new(capacity, parallelism, queue);
    }

    private static int Parse(string value, string name, int min, int max)
    {
        return !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed < min || parsed > max
            ? throw new ArgumentException($"Invalid CMAKEWORKFLOW_HOST_{name}.")
            : parsed;
    }
}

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
        _ = meter.CreateObservableCounter("cmwf.host.leases.acquired", () => Snapshot().SuccessfulLeases, unit: "{lease}");
        _ = meter.CreateObservableCounter("cmwf.host.leases.failed", () => Snapshot().FailedLeases, unit: "{lease}");
    }

    internal int BuildParallelism => options.BuildParallelism;

    internal int Demand(int jobs, bool exclusive)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jobs);
        int perNode = exclusive ? 1 : options.BuildParallelism;
        return jobs > options.CpuBudget / perNode
            ? throw new InvalidOperationException("host_resource_demand_exceeds_budget")
            : exclusive ? options.CpuBudget : jobs * perNode;
    }

    internal Task<RateLimitLease> AcquireAsync(int permits, CancellationToken ct) =>
        limiter.AcquireAsync(permits, ct).AsTask();

    internal HostResourceSnapshot Snapshot()
    {
        RateLimiterStatistics statistics = limiter.GetStatistics()
            ?? throw new InvalidOperationException("Host limiter statistics unavailable.");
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
