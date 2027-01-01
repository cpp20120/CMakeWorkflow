using System.Text.Json;
using CMakeWorkflow.Contracts.Docker;

namespace CMakeWorkflow.Scripting;

public sealed partial class Workflow
{
    /// <summary>Freezes the selected roots and their prerequisite closure in declaration order.</summary>
    public WorkflowManifest ComposeDocker(IEnumerable<DockerWorkflowStep> steps, params string[] roots)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(roots);
        DockerWorkflowStep[] declared = [.. steps];
        Dictionary<string, DockerWorkflowStep> byId = declared.ToDictionary(step => step.Id, StringComparer.Ordinal);
        HashSet<string> included = new(StringComparer.Ordinal);
        Stack<string> pending = new(roots.Length == 0 ? byId.Keys : roots);
        while (pending.TryPop(out string? id))
        {
            if (!included.Add(id))
            {
                continue;
            }

            if (!byId.TryGetValue(id, out DockerWorkflowStep? step))
            {
                throw new ArgumentException("Unknown Docker workflow dependency.", nameof(steps));
            }

            foreach (string dependency in step.Dependencies)
            {
                pending.Push(dependency);
            }
        }

        DockerWorkflowDefinition graph = new([.. declared.Where(step => included.Contains(step.Id))]);
        return graph.Nodes.Any(step => step.Docker is not null)
            ? new(Name, JsonSerializer.SerializeToUtf8Bytes(graph, DockerWorkflowJson.Default.DockerWorkflowDefinition),
                "process", graph)
            : throw new ArgumentException("Select at least one Docker step.", nameof(steps));
    }
}
