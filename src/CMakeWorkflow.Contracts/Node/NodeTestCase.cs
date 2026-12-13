using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeTestCase(
    string Id,
    string Suite,
    string Name,
    NodeTestOutcome Outcome,
    int Attempt = 1,
    double? DurationSeconds = null,
    string? Message = null,
    string? Source = null,
    int? Line = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AssertionCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<string>? Attachments { get; init; }
}