using System.Collections.Immutable;
using CMakeWorkflow.Contracts.Node;

namespace CMakeWorkflow.Contracts.DotNet;

/// <summary>One SDK-bound operation. Paths and fingerprints are relative to the authoritative Workspace.</summary>
public sealed record DotNetExecutionSpec(string Project, string ToolchainLock, DotNetOperationKind Kind)
{
    public string? Configuration { get; init; }
    public string? Platform { get; init; }
    public string? Framework { get; init; }
    public string? RuntimeIdentifier { get; init; }
    public bool? SelfContained { get; init; }
    public bool NativeAot { get; init; }
    public bool Trimmed { get; init; }
    public bool ReadyToRun { get; init; }
    public bool SingleFile { get; init; }
    public bool NoRestore { get; init; }
    public bool NoBuild { get; init; }
    public bool LockedRestore { get; init; }
    public bool ForceEvaluate { get; init; }
    public bool StaticGraphRestore { get; init; }
    public bool Offline { get; init; }
    public int? MaxCpuCount { get; init; }
    public string? Entry { get; init; }
    public string? OutputDirectory { get; init; }
    public string? NuGetConfig { get; init; }
    public ImmutableArray<string> PackageSources { get; init; } = [];
    public ImmutableSortedDictionary<string, string>? GlobalProperties { get; init; }
    public ImmutableArray<string> Targets { get; init; } = [];
    public ImmutableArray<NodeExecutionInput> Inputs { get; init; } = [];
    public ImmutableArray<NodeExecutionArtifact> Artifacts { get; init; } = [];
    public DotNetTestRunner TestRunner { get; init; }
    public string? TestFilter { get; init; }
    public bool ListTests { get; init; }
    public string? Binlog { get; init; }
    public DotNetDiagnosticProfile Profile { get; init; }
    public bool Cache { get; init; }
}
