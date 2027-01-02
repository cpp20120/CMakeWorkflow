using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace CMakeWorkflow.Framework;

// Standard diagnostics, emitted only at activation/extension control-plane
// boundaries. Metrics have bounded operation/outcome tags, no paths or secrets.
internal static class PluginDiagnostics
{
    internal const string Name = "CMakeWorkflow.Framework.Plugins";
    private static readonly ActivitySource Activities = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("plugin.operation.duration", "ms");

    internal sealed class Operation : IDisposable
    {
        private readonly string operation;
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly Activity? activity;
        private bool succeeded;

        internal Operation(string operation)
        {
            this.operation = operation;
            activity = Activities.StartActivity(operation);
        }

        internal void Complete() => succeeded = true;

        public void Dispose()
        {
            _ = activity?.SetStatus(succeeded ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            activity?.Dispose();
            Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("outcome", succeeded ? "success" : "failure"));
        }
    }
}
