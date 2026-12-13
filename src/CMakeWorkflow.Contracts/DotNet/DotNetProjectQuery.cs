namespace CMakeWorkflow.Contracts.DotNet;

/// <summary>Controls static discovery and, only when authorized, out-of-process MSBuild inspection.</summary>
public sealed record DotNetProjectQuery(
    string? Project = null,
    string? ToolchainLock = null,
    bool AuthorizeEvaluation = false)
{
    public string? Configuration { get; init; }
    public string? Platform { get; init; }
    public string? TargetFramework { get; init; }
    public string? RuntimeIdentifier { get; init; }
    public IReadOnlyDictionary<string, string> GlobalProperties { get; init; } = new Dictionary<string, string>();
}