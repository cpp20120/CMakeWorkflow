namespace CMakeWorkflow.Commands;

internal static class PipelineStorageCommand
{
    internal static async Task<int> ExecuteAsync(IPipelineStorageAdministration storage, string[] args, CancellationToken ct)
    {
        switch (args)
        {
            case ["storage", "plan", string ledger, string plan]:
                Console.WriteLine((await storage.PlanAsync(new(ledger, plan), ct)).Sha256);
                break;
            case ["storage", "apply", string ledger, string plan, string approval, string backup, "--offline"]:
                _ = await storage.ApplyOfflineAsync(new(ledger, plan, approval, backup), ct);
                break;
            default:
                throw new ArgumentException(
                    "Use pipeline storage plan LEDGER PLAN or pipeline storage apply LEDGER PLAN SHA256 BACKUP --offline.");
        }

        return 0;
    }
}