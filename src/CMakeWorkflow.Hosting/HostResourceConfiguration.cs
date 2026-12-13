using System.Globalization;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Extensions.Configuration;

namespace CMakeWorkflow.Host.Transport;

// Translate process configuration into a pure Host runtime policy.
internal static class HostResourceConfiguration
{
    internal static HostResourceOptions? Read(IConfiguration configuration)
    {
        string? budget = configuration["CPU_BUDGET"];
        if (budget is null)
        {
            return configuration["BUILD_PARALLELISM"] is not null || configuration["QUEUE_PERMITS"] is not null
                ? throw new ArgumentException(
                    "CMAKEWORKFLOW_HOST_CPU_BUDGET is required to configure resource governance.")
                : null;
        }

        int capacity = Parse(budget, "CPU_BUDGET", 1, 65536);
        int parallelism = Parse(configuration["BUILD_PARALLELISM"] ?? "1", "BUILD_PARALLELISM", 1, capacity);
        int queue = Parse(configuration["QUEUE_PERMITS"] ?? "256", "QUEUE_PERMITS", 0, 1048576);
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