using System.Reflection;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.Core;
using CMakeWorkflow.Storage.Documents;

internal static class ExecutionBoundaryTests
{
    internal static void Run()
    {
        Assembly evidence = typeof(WorkflowReport).Assembly;
        Assembly persistence = typeof(WorkflowJson).Assembly;
        Require(evidence.GetName().Name == "CMakeWorkflow.Execution.Evidence" &&
            typeof(NodeResult).Assembly == evidence && typeof(NativeExecutionReport).Assembly == evidence &&
            typeof(WorkflowProfileEvidence).Assembly == evidence, "Execution evidence has the wrong assembly owner.");
        Require(persistence.GetName().Name == "CMakeWorkflow.Execution.Persistence",
            "Execution serialization has the wrong assembly owner.");
        Require(!evidence.GetReferencedAssemblies().Any(static reference =>
            reference.Name is { } name &&
            (name == "CMakeWorkflow" || (name.StartsWith("CMakeWorkflow.", StringComparison.Ordinal) &&
            name != "CMakeWorkflow.Contracts") || name.StartsWith("Capnp.", StringComparison.Ordinal) ||
            name.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal) || name.StartsWith("SQLitePCLRaw", StringComparison.Ordinal))),
            "Execution evidence depends on an implementation assembly.");
        Require(!typeof(DocumentStore).Assembly.GetReferencedAssemblies().Any(static reference =>
            reference.Name == "CMakeWorkflow.CMake") && !persistence.GetReferencedAssemblies().Any(static reference =>
            reference.Name == "CMakeWorkflow.CMake"), "Document storage or execution persistence still references CMake.");
        Require(!typeof(DocumentStore).Assembly.GetReferencedAssemblies().Any(static reference =>
            reference.Name is "CMakeWorkflow.Pipelines" or "CMakeWorkflow.Pipelines.Persistence" or
                "CMakeWorkflow.Pipelines.Coordinator" or "CMakeWorkflow.Pipelines.GitHub" or
                "CMakeWorkflow.Pipelines.Federation"), "Document storage references pipeline orchestration or ledger implementation.");
        Console.WriteLine("Execution evidence and document storage assembly boundaries passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}
