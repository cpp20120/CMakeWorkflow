using System.Reflection;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.History.Storage;

internal static class HistoryAssemblyBoundaryTests
{
    internal static void Run()
    {
        Assembly history = typeof(HistoryStore).Assembly;
        Assembly evidence = typeof(FuzzRunReport).Assembly;
        if (evidence.GetName().Name != "CMakeWorkflow.Campaigns.Evidence" ||
            typeof(WorkflowReportReader).Assembly.GetName().Name != "CMakeWorkflow.Execution.Persistence")
        {
            throw new InvalidDataException("History evidence types have incorrect assembly owners.");
        }

        HashSet<string> visited = new(StringComparer.Ordinal);
        Queue<Assembly> pending = new();
        pending.Enqueue(history);
        pending.Enqueue(evidence);
        while (pending.TryDequeue(out Assembly? assembly))
        {
            foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name is not { } name || !name.StartsWith("CMakeWorkflow.", StringComparison.Ordinal))
                {
                    continue;
                }

                if (name is "CMakeWorkflow.CMake" or "CMakeWorkflow.Campaigns" or "CMakeWorkflow.Host" or
                    "CMakeWorkflow.Profiling" or "CMakeWorkflow.Developer")
                {
                    throw new InvalidDataException(
                        $"History dependency closure reaches executor: {assembly.GetName().Name} -> {name}.");
                }

                if (visited.Add(name))
                {
                    pending.Enqueue(Assembly.Load(reference));
                }
            }
        }

        Console.WriteLine("History and campaign evidence assembly boundaries passed.");
    }
}