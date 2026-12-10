using System.Diagnostics.CodeAnalysis;
using CMakeWorkflow.Profiling.Analysis;
using LTTngCds.CookerData;
using Microsoft.Performance.SDK;
using Microsoft.Performance.SDK.Extensibility;
using Microsoft.Performance.SDK.Extensibility.DataCooking;
using Microsoft.Performance.SDK.Extensibility.DataCooking.SourceDataCooking;

namespace CMakeWorkflow.PerfToolkitReader;

[SuppressMessage("Performance", "CA1812", Justification = "Microsoft.Performance.Toolkit.Engine discovers and instantiates this source cooker from the explicitly admitted worker assembly when the LTTng/CMakeWorkflowLttngObservation cooker path is enabled.")]
internal sealed class LttngObservationCooker : SourceDataCooker<LTTngEvent, LTTngContext, string>
{
    internal static readonly DataCookerPath CookerPath = DataCookerPath.ForSource(LTTngConstants.SourceId, "CMakeWorkflowLttngObservation");
    internal static readonly DataOutputPath OutputPath = DataOutputPath.ForSource(
        LTTngConstants.SourceId, "CMakeWorkflowLttngObservation", nameof(Observation));
    internal static readonly DataOutputPath SchedulerPath = DataOutputPath.ForSource(
        LTTngConstants.SourceId, "CMakeWorkflowLttngObservation", nameof(Scheduling));
    internal static int? TargetPid { get; set; }
    internal static bool SchedulerEnabled { get; set; }
    private readonly LttngSchedulerEvents scheduler = new(TargetPid);

    public LttngObservationCooker() : base(CookerPath) { }

    public override string Description => "Observe CTF event bounds and positive discarded-event counters.";
    public override ReadOnlyHashSet<string> DataKeys { get; } = new(new HashSet<string>(StringComparer.Ordinal));
    public override SourceDataCookerOptions Options => SourceDataCookerOptions.ReceiveAllDataElements;

    [DataOutput]
    public (long Count, long First, long Last, bool Discarded) Observation { get; private set; }
    [DataOutput]
    public LinuxSchedulerReconstruction.Result Scheduling => scheduler.Complete(Observation.Discarded);

    public override DataProcessingResult CookDataElement(LTTngEvent data, LTTngContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (long count, long first, long last, bool discarded) = Observation;
        long time = data.Timestamp.ToNanoseconds;
        Observation = (count + 1, count == 0 ? time : Math.Min(first, time), count == 0 ? time : Math.Max(last, time),
            discarded || data.DiscardedEvents > 0);
        if (SchedulerEnabled)
        {
            scheduler.Observe(data, context);
        }
        return DataProcessingResult.Processed;
    }
}
