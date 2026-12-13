using System.Text.Json;
using CMakeWorkflow.Contracts.Node;

namespace CMakeWorkflow.Scripting;

public sealed partial class Workflow
{
    /// <summary>Declares a Node.js step with typed runtime and operation options.</summary>
    public NodeOperationRef Node(NodeWorkflowStep step, IEnumerable<NodeOperationRef>? after = null)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(step.Node);
        Identifier(step.Id, nameof(step));
        NodeOperationRef[] references = after is null ? [] : [.. after.Distinct()];
        foreach (NodeOperationRef dependency in references)
        {
            RequireOwned(dependency);
        }

        return new(this, step with { Dependencies = [.. references.Select(dependency => dependency.Id)] }, references);
    }

    /// <summary>Freezes Node.js roots and their transitive prerequisites into the process-domain manifest.</summary>
    public WorkflowManifest ComposeNode(IEnumerable<NodeOperationRef> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        NodeWorkflowDefinition manifest = new([.. Closure(roots).Cast<NodeOperationRef>().Select(node => node.Step)]);
        return new(Name, JsonSerializer.SerializeToUtf8Bytes(manifest, NodeWorkflowJson.Default.NodeWorkflowDefinition),
            "process");
    }
}