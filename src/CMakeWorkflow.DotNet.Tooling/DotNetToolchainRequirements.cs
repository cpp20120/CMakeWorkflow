namespace CMakeWorkflow.DotNet.Tooling;

/// <summary>Workspace constraints used when selecting a managed SDK.</summary>
public sealed record DotNetToolchainRequirements(string? SdkVersion = null, string? WorkingDirectory = null)
{
    public DotNetRuntimeKind? Runtime { get; init; }
    public string? RuntimeVersion { get; init; }
    public string? Workload { get; init; }
}

public enum DotNetRuntimeKind
{
    MicrosoftNet,
    AspNetCore,
    WindowsDesktop
}
