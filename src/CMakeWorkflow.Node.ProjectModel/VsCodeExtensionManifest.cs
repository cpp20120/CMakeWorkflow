using System.Collections.Immutable;
using System.Text.Json;

namespace CMakeWorkflow.Node.ProjectModel;

/// <summary>Extension package declarations observed without loading extension code.</summary>
public sealed record VsCodeExtensionManifest(
    string? Name,
    string? Publisher,
    string? Version,
    string Engine,
    string? Main,
    string? Browser,
    ImmutableArray<string> ActivationEvents,
    ImmutableArray<string> Dependencies,
    ImmutableArray<string> ExtensionPack,
    JsonElement? Contributions,
    JsonElement? Packaging);