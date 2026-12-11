namespace CMakeWorkflow.Performance;

internal sealed record LatencySummary(int Count, double P50, double P95, double P99, double Maximum)
{
    internal static LatencySummary From(IEnumerable<double> observations)
    {
        double[] sorted = [.. observations.Order()];
        return sorted.Length == 0 || sorted.Any(value => !double.IsFinite(value) || value < 0)
            ? throw new InvalidDataException("Invalid latency observations.")
            : new(sorted.Length, Percentile(.50), Percentile(.95), Percentile(.99), sorted[^1]);

        double Percentile(double p) => sorted[(int)Math.Ceiling(sorted.Length * p) - 1];
    }
}
