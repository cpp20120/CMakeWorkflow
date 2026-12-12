using CMakeWorkflow.Contracts.DotNet;

namespace CMakeWorkflow.Scripting;

/// <summary>A frozen .NET operation participating in the normal workflow composition graph.</summary>
public sealed class DotNetOperationRef : NodeRef
{
    internal DotNetOperationRef(Workflow owner, DotNetWorkflowStep step, NodeRef[] prerequisites)
        : base(owner, step.Id, null, prerequisites, default)
    {
        Step = step;
    }

    public DotNetWorkflowStep Step { get; }
}
