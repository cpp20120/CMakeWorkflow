using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Pipelines.Persistence;

namespace CMakeWorkflow.Commands;

internal static class PipelineStorageCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        switch (args)
        {
            case ["storage", "plan", string ledger, string plan]:
                Console.WriteLine(await PipelineLedger.PlanMigrationAsync(ledger, plan, ct));
                break;
            case ["storage", "apply", string ledger, string plan, string approval, string backup, "--offline"]:
                PipelineLedger.ApplyMigration(ledger, plan, approval, backup,
                    fault => RecoveryFaults.HitAsync(fault, null, ct).GetAwaiter().GetResult(), ct);
                break;
            default:
                throw new ArgumentException(
                    "Use pipeline storage plan LEDGER PLAN or pipeline storage apply LEDGER PLAN SHA256 BACKUP --offline.");
        }

        return 0;
    }
}