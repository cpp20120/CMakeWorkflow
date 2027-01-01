namespace CMakeWorkflow.PluginSdk;

/// <summary>Produces a typed workflow for review and normal admission. No execution authority is supplied.</summary>
public interface IWorkflowPlugin<T>
{
    ValueTask<T> CreateAsync(CancellationToken cancellationToken);
}
