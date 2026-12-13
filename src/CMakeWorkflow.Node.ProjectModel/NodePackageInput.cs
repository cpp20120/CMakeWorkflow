using System.Collections.Immutable;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

internal sealed record NodePackageInput(
    EcosystemProject Project,
    NodePackageManifest Manifest,
    ImmutableArray<string> Files,
    ImmutableArray<NodeLockfile> Lockfiles);