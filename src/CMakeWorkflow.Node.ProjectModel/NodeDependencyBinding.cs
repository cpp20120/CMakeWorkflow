namespace CMakeWorkflow.Node.ProjectModel;

public enum NodeDependencyBinding
{
    ExternalDeclaration,
    WorkspaceReference,
    LocalReference,
    WorkspaceCandidate,
    Unresolved,
    Ambiguous,
    Unsupported
}