using System.Reflection;
using System.Text.Json;
using CMakeWorkflow.Host.Protocol;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static class OperationPersistenceBoundaryTests
{
    internal static void Run()
    {
        Assembly ledger = typeof(DurableAcceptanceStore).Assembly;
        Require(ledger.GetName().Name == "CMakeWorkflow.Operations.Persistence" &&
                typeof(WorkflowStorageFormats).Assembly == ledger &&
                typeof(WorkflowDispatchReceipts).Assembly == ledger &&
                typeof(DurableExecutionCoordinator).Assembly.GetName().Name == "CMakeWorkflow.Host" &&
                !ledger.GetReferencedAssemblies().Any(static reference =>
                    reference.Name is "CMakeWorkflow.Host" or "StreamJsonRpc"),
            "Operation ledger must not depend on Host dispatch or RPC transport.");
        string[][] selections = [[], ["configure", "build", "run"], ["quote\"", "slash\\", "<tag>", "é"]];
        foreach (string[] selection in selections)
        {
            byte[] expected = JsonSerializer.SerializeToUtf8Bytes(selection, HostJson.Default.StringArray);
            byte[] actual = JsonSerializer.SerializeToUtf8Bytes(selection, OperationLedgerJson.Default.StringArray);
            Require(actual.AsSpan().SequenceEqual(expected), "Persisted node selection JSON bytes changed.");
            Require(
                (JsonSerializer.Deserialize(actual, OperationLedgerJson.Default.StringArray) ?? [])
                .SequenceEqual(selection),
                "Persisted node selection round trip changed.");
        }

        Console.WriteLine("Operation persistence ownership and selection JSON byte parity passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}