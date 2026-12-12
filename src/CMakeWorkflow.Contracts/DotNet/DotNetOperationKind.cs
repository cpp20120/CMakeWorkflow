namespace CMakeWorkflow.Contracts.DotNet;

public enum DotNetOperationKind
{
    Unspecified,
    Restore,
    Build,
    Rebuild,
    Clean,
    Test,
    Run,
    ExecuteAssembly,
    Publish,
    Pack,
    FormatVerify,
    MsBuild,
    RunFile,
    Tool,
    ExecuteNative
}
