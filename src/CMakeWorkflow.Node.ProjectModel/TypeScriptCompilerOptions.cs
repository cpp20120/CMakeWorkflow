namespace CMakeWorkflow.Node.ProjectModel;

public sealed record TypeScriptCompilerOptions(
    string? RootDirectory = null,
    string? OutputDirectory = null,
    string? Module = null,
    string? ModuleResolution = null,
    string? Target = null,
    bool? Composite = null,
    bool? NoEmit = null,
    bool? Declaration = null,
    bool? Incremental = null)
{
    internal TypeScriptCompilerOptions Overlay(TypeScriptCompilerOptions values) => new(
        values.RootDirectory ?? RootDirectory, values.OutputDirectory ?? OutputDirectory, values.Module ?? Module,
        values.ModuleResolution ?? ModuleResolution, values.Target ?? Target, values.Composite ?? Composite,
        values.NoEmit ?? NoEmit, values.Declaration ?? Declaration, values.Incremental ?? Incremental);
}