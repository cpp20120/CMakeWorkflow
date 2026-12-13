using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Node.Tooling;

public sealed record NodeManagerDistribution(
    NodePackageManager Kind,
    NodeManagerFlavor Flavor,
    string Version,
    string EntryPoint,
    ManagedToolRelease? Distribution,
    string RuntimeRange,
    string? IntegritySha512);