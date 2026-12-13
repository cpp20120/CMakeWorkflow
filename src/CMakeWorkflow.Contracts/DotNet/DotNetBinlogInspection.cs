using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.DotNet;

/// <summary>Structured MSBuild events replayed by the isolated admitted-SDK worker.</summary>
public sealed record DotNetBinlogInspection(
    int SchemaVersion,
    long SourceBytes,
    ImmutableArray<DotNetBinlogEvent> Events)
{
    /// <summary>SHA-256 of the snapshotted MSBuild binlog used for replay.</summary>
    public string? SourceSha256 { get; init; }
}

public sealed record DotNetBinlogEvent(
    string Kind,
    DateTime Timestamp,
    int? NodeId,
    int? ProjectContextId,
    int? TargetId,
    int? TaskId,
    string Message,
    bool Diagnostic)
{
    public int? SubmissionId { get; init; }
    public int? ProjectInstanceId { get; init; }
    public int? ParentProjectContextId { get; init; }
    public string? ProjectFile { get; init; }
    public string? TargetName { get; init; }
    public string? TaskName { get; init; }
    public bool? Succeeded { get; init; }
    public string? DiagnosticCode { get; init; }
    public int? DiagnosticLine { get; init; }
    public int? DiagnosticColumn { get; init; }
    public bool CompilerInvocationObserved { get; init; }
    public string? TargetSkipReason { get; init; }
    public ImmutableSortedDictionary<string, string>? EvaluatedProperties { get; init; }
}