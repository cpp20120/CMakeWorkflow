using System.Collections.Immutable;

namespace CMakeWorkflow.Ecosystems;

/// <summary>Registry built explicitly at the composition root. No reflection or assembly scanning.</summary>
public sealed class EcosystemProviders
{
    private readonly IEcosystemProvider[] providers;

    public EcosystemProviders(params IEcosystemProvider[] providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        this.providers = [.. providers.OrderBy(provider => provider.Id.Value, StringComparer.Ordinal)];
        if (this.providers.Select(provider => provider.Id).Distinct().Count() != this.providers.Length)
        {
            throw new ArgumentException("Ecosystem provider IDs must be unique.", nameof(providers));
        }
    }

    public EcosystemDiscovery Discover(EcosystemWorkspace workspace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ImmutableArray<EcosystemProject>.Builder projects = ImmutableArray.CreateBuilder<EcosystemProject>();
        ImmutableArray<EcosystemDiagnostic>.Builder diagnostics = ImmutableArray.CreateBuilder<EcosystemDiagnostic>();
        foreach (string directory in workspace.Directories(diagnostics, cancellationToken))
        {
            foreach (IEcosystemProvider provider in providers)
            {
                IEnumerable<EcosystemProject> discovered = provider is IEcosystemMultiProjectProvider multi
                    ? multi.DiscoverProjects(workspace, directory)
                    : provider.Discover(workspace, directory) is { } singleProject
                        ? [singleProject]
                        : [];
                foreach (EcosystemProject project in discovered)
                {
                    projects.Add(project);
                }
            }
        }

        return new(1, workspace.Id, projects.ToImmutable(),
        [
            .. diagnostics.OrderBy(item => item.Path, StringComparer.Ordinal)
                .ThenBy(item => item.Code, StringComparer.Ordinal)
        ]);
    }
}