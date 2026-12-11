using CMakeWorkflow.Contracts.Node;

namespace CMakeWorkflow.Scripting;

/// <summary>A frozen Node.js step participating in the normal workflow composition graph.</summary>
public sealed class NodeOperationRef : NodeRef
{
    internal NodeOperationRef(Workflow owner, NodeWorkflowStep step, NodeRef[] prerequisites)
        : base(owner, step.Id, null, prerequisites, default)
    {
        Step = step;
    }

    public NodeWorkflowStep Step { get; }
}
