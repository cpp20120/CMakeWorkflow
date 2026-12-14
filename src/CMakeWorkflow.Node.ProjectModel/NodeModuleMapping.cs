using System.Collections.Immutable;
using System.Text.Json;

namespace CMakeWorkflow.Node.ProjectModel;

/// <summary>A declared exports/imports value. Mapping keys retain their source order.</summary>
public sealed record NodeModuleMapping(
    NodeModuleMappingKind Kind,
    string? Target,
    ImmutableArray<NodeModuleMappingEntry> Entries,
    ImmutableArray<NodeModuleMapping> Fallbacks,
    JsonElement? UnsupportedValue);