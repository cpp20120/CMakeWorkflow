using System.Text.Json.Serialization;
namespace CMakeWorkflow.Client.Profiling;

/// <summary>Prepare a checked immutable replay DAG, without starting profilers.</summary>
public sealed record PrepareReplayProfileOptions(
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
