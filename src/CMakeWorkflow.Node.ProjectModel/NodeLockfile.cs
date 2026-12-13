using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

/// <summary>Content evidence for a lock owned by this package root.</summary>
public sealed record NodeLockfile(
    EcosystemProjectId Owner,
    string Path,
    NodeLockfileKind Kind,
    NodePackageManager Manager,
    string Sha256,
    string? FormatVersion,
    bool Supported);