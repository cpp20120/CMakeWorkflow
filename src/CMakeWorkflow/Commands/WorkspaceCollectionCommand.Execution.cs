using System.Globalization;
using System.Text.Json.Serialization;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Commands;

internal static partial class WorkspaceCollectionCommand
{
    private static Task<int> ExecuteExecutionAsync(WorkspaceCatalog catalog, string[] args, CancellationToken ct) =>
        args switch
        {
            ["migrate", "--offline"] => Task.FromResult(MigrateExecution(catalog, ct)),
            ["inspect" or "status" or "receipt", string operation] => Task.FromResult(WriteExecution(
                catalog.InspectCollectionExecution(
                    new(WorkspaceIdentity.Parse(operation))), requireCompletion: args[0] == "receipt")),
            ["unit", string operation, string position] => Task.FromResult(Write(catalog.InspectCollectionExecutionUnit(
                    new(WorkspaceIdentity.Parse(operation)),
                    int.Parse(position, NumberStyles.None, CultureInfo.InvariantCulture)),
                WorkspaceCollectionExecutionJson.Default.CollectionUnitReceipt)),
            ["reconcile" or "resume" or "abandon", string operation, "--offline"] => ResumeExecutionAsync(catalog,
                new(WorkspaceIdentity.Parse(operation)),
                args[0], ct),
            _ => Task.FromResult(CliUsage.Write())
        };

    private static int MigrateExecution(WorkspaceCatalog catalog, CancellationToken ct)
    {
        catalog.UpgradeCollectionExecution(ct);
        return Write(new MigrateProjection(4), WorkspaceRetentionJson.Default.MigrateProjection);
    }

    private static async Task<int> ApplyExecutionAsync(WorkspaceCatalog catalog, string path, string sha,
        CollectionExecutionId id,
        Guid? approvalId, CancellationToken ct) =>
        WriteOutcome(await new LocalWorkspaceAdministration(catalog).ApplyCollectionOfflineAsync(path, sha, id, approvalId, ct));

    private static async Task<int> ResumeExecutionAsync(WorkspaceCatalog catalog, CollectionExecutionId id,
        string action, CancellationToken ct)
    {
        LocalWorkspaceAdministration service = new(catalog);
        CollectionExecutionOutcome outcome = await (action switch
        {
            "reconcile" => service.ReconcileCollectionOfflineAsync(id, ct),
            "resume" => service.ResumeCollectionOfflineAsync(id, ct),
            "abandon" => service.AbandonCollectionOfflineAsync(id, ct),
            _ => throw new ArgumentException("Unknown collection recovery action.", nameof(action))
        });
        return WriteOutcome(outcome);
    }

    private static int WriteOutcome(CollectionExecutionOutcome outcome)
    {
        if (outcome.Receipt is { } receipt)
        {
            _ = Write(receipt, WorkspaceCollectionExecutionJson.Default.CollectionExecutionReceipt);
        }
        else if (outcome.Validation is { } validation)
        {
            _ = Write(validation, WorkspaceCollectionJson.Default.CollectionValidation);
        }
        else if (outcome.Reconciliation is { } reconciliation)
        {
            _ = Write(reconciliation, WorkspaceCollectionExecutionJson.Default.CollectionExecutionReconciliation);
        }

        return outcome.Success ? 0 : 1;
    }

    private static int WriteExecution(CollectionExecutionReceipt receipt, bool requireCompletion = false)
    {
        _ = Write(receipt, WorkspaceCollectionExecutionJson.Default.CollectionExecutionReceipt);
        return !requireCompletion || !receipt.RecoveryRequired ? 0 : 1;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CollectionExecutionReceipt))]
[JsonSerializable(typeof(CollectionUnitReceipt))]
[JsonSerializable(typeof(CollectionExecutionReconciliation))]
internal sealed partial class WorkspaceCollectionExecutionJson : JsonSerializerContext;