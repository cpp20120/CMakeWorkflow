using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.DotNet;

/// <summary>Bounded managed runtime evidence decoded from a verified .NET EventPipe trace.</summary>
public sealed record DotNetEventPipeInspection(
    int SchemaVersion,
    string Format,
    long SourceBytes,
    string SourceSha256,
    DateTime? FirstObservedUtc,
    DateTime? LastObservedUtc,
    int EventsRead,
    long EventsLost,
    bool EventLimitReached,
    ImmutableSortedDictionary<string, long> EventCounts,
    long? SampledAllocationBytes,
    ImmutableArray<DotNetEventPipeSample> CpuStackSamples,
    ImmutableArray<DotNetEventPipeCounter> RuntimeCounters);

/// <summary>Managed frames resolved using metadata in the trace rather than operating-system sampling.</summary>
public sealed record DotNetEventPipeSample(
    int ProcessId,
    int ThreadId,
    double MillisecondsFromStart,
    ImmutableArray<string> ManagedFrames);

/// <summary>A supported runtime counter value observed in the trace.</summary>
public sealed record DotNetEventPipeCounter(
    int ProcessId,
    double MillisecondsFromStart,
    string Name,
    string Aggregation,
    double Value);