using System.Text.Json.Serialization;
namespace CMakeWorkflow.Host.Profiling;

// Preparation returns a legacy manifest or a retained native workflow identifier.
public sealed record ProfileReplayPrepareRequest(
    string RequestId,
    string ResultsDirectory,
    string BaselineDirectory,
    string CandidateDirectory,
    string NodeId,
    string? CaseName = null,
    int HarnessIndex = 0,
    string Backend = "auto",
    double TimeoutSeconds = 300)
{
    /// <summary>Use a retained binary workflow in an explicitly initialized native workspace.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Native { get; init; }
}
