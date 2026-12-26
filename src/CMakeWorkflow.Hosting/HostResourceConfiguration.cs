using System.Globalization;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Extensions.Configuration;

namespace CMakeWorkflow.Host.Transport;

// Translate process configuration into a pure Host runtime policy.
internal static class HostResourceConfiguration
{
    internal static HostResourceOptions? Read(IConfiguration configuration) =>
        Read(configuration["CPU_BUDGET"], configuration["BUILD_PARALLELISM"], configuration["QUEUE_PERMITS"]);

    internal static HostResourceOptions? Read(string? budget, string? buildParallelism, string? queuePermits)
    {
        if (budget is null)
        {
            return buildParallelism is not null || queuePermits is not null
                ? throw new ArgumentException(
                    "CMAKEWORKFLOW_HOST_CPU_BUDGET is required to configure resource governance.")
                : null;
        }

        int capacity = Parse(budget, "CPU_BUDGET", 1, 65536);
        int parallelism = Parse(buildParallelism ?? "1", "BUILD_PARALLELISM", 1, capacity);
        int queue = Parse(queuePermits ?? "256", "QUEUE_PERMITS", 0, 1048576);
        return new(capacity, parallelism, queue);
    }

    private static int Parse(string value, string name, int min, int max)
    {
        return !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed < min ||
               parsed > max
            ? throw new ArgumentException($"Invalid CMAKEWORKFLOW_HOST_{name}.")
            : parsed;
    }
}