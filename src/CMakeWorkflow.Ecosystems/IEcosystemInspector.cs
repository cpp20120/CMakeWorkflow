namespace CMakeWorkflow.Ecosystems;

public interface IEcosystemInspector<TInspection> : IEcosystemProvider
{
    Task<TInspection> InspectAsync(EcosystemWorkspace workspace, CancellationToken cancellationToken);
}
