namespace CMakeWorkflow.Contracts.Node;

public enum NodeOperationKind
{
    Unspecified,
    Restore,
    Script,
    EntryPoint,
    Compile,
    TypeCheck,
    Lint,
    FormatCheck,
    Build,
    Test,
    Package,
    PublishPlan,
    Publish,
    ViteBuild,
    LocalTool,
    ExternalTest,
    Vsix,
    ExtensionTest,
    VsCodeCli
}