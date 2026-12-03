using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal static class ProvisioningCommand
{
    internal const string Usage = "tooling provision discover | plan REQUEST.json | apply PLAN.json --plan-sha SHA | reconcile PLAN.json --plan-sha SHA";

    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken)
    {
        ToolingService tooling = new(new SystemToolingRuntime(), new VerifiedCMakeInstaller());
        ProvisioningEngine engine = tooling.CreateProvisioningEngine();
        ProvisioningJson json = ProvisioningJson.Default;
        switch (args)
        {
            case ["discover"]:
                await WriteAsync(await engine.DiscoverAsync(cancellationToken), json.ImmutableArrayProvisioningInventoryItem);
                return 0;
            case ["plan", string requestPath]:
                ProvisioningRequest request = await ReadAsync(requestPath, json.ProvisioningRequest, cancellationToken);
                ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
                await WriteAsync(plan, json.ProvisioningPlan);
                await Console.Error.WriteLineAsync("Provisioning plan SHA-256: " + ProvisioningEngine.ApprovalSha256(plan));
                return 0;
            case ["apply" or "reconcile", string planPath, "--plan-sha", string approval]:
                plan = await ReadAsync(planPath, json.ProvisioningPlan, cancellationToken);
                if (args[0] == "apply")
                {
                    ProvisioningResult result = await engine.ApplyAsync(plan, approval, cancellationToken);
                    await WriteAsync(result, json.ProvisioningResult);
                    return result.Binding is null ? 2 : 0;
                }

                ImmutableArray<ProvisioningOutcome> outcomes = await engine.ReconcileAsync(plan, approval, cancellationToken);
                await WriteAsync(outcomes, json.ImmutableArrayProvisioningOutcome);
                return outcomes.All(outcome => outcome.Observation.State is ProvisioningState.AlreadySatisfied or ProvisioningState.Installed)
                    ? 0 : 2;
            default:
                throw new ArgumentException(Usage);
        }
    }

    private static Task WriteAsync<T>(T value, JsonTypeInfo<T> type) =>
        Console.Out.WriteLineAsync(JsonSerializer.Serialize(value, type));

    private static async Task<T> ReadAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        await using FileStream stream = File.OpenRead(path);
        return stream.Length <= 4 * 1024 * 1024
            ? await JsonSerializer.DeserializeAsync(stream, type, cancellationToken)
                ?? throw new InvalidDataException("Expected a provisioning document.")
            : throw new InvalidDataException("Provisioning document exceeds 4 MiB.");
    }
}
