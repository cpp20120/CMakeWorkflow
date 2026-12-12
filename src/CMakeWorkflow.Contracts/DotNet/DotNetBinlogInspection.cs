using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.DotNet;

/// <summary>Structured MSBuild events replayed by the isolated admitted-SDK worker.</summary>
public sealed record DotNetBinlogInspection(int SchemaVersion, long SourceBytes, ImmutableArray<DotNetBinlogEvent> Events);

public sealed record DotNetBinlogEvent(string Kind, DateTime Timestamp, int? NodeId, int? ProjectContextId,
    int? TargetId, int? TaskId, string Message, bool Diagnostic);
