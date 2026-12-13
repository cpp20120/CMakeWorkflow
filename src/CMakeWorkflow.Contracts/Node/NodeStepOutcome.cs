using System.Text.Json.Serialization;

namespace CMakeWorkflow.Contracts.Node;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record NodeStepOutcome(
    string Id,
    string Status,
    string? Error,
    int? ExitCode,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? ActionCacheKey = null);