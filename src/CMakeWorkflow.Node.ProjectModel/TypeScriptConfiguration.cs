using System.Collections.Immutable;

namespace CMakeWorkflow.Node.ProjectModel;

public sealed record TypeScriptConfiguration(
    string Path,
    ImmutableArray<string> Extends,
    ImmutableArray<string> References,
    TypeScriptCompilerOptions Declared,
    TypeScriptCompilerOptions? Effective);