using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal static class ProvisioningCommand
{
    internal const string Usage =
        "tooling provision discover | plan REQUEST.json | apply PLAN.json --plan-sha SHA | reconcile PLAN.json --plan-sha SHA | native plan/verify/lock REQUEST.json | native verify-lock SHA | native apply/reconcile REQUEST.json PLAN.json --plan-sha SHA";

    internal static async Task<int> ExecuteAsync(string[] args, Func<VerifiedCMakeInstaller>? createInstaller,
        IEnumerable<IProvisioningProvider>? providers, IEnumerable<ProvisioningCandidate>? candidates,
        CancellationToken cancellationToken)
    {
        if (args is ["native", .. string[] native])
        {
            return await ExecuteNativeAsync(native, cancellationToken);
        }

        ToolingService tooling = new(new SystemToolingRuntime(), createInstaller?.Invoke() ?? new VerifiedCMakeInstaller());
        ProvisioningEngine engine = tooling.CreateProvisioningEngine(await SourcesAsync(cancellationToken), providers, candidates,
            PackageManagerKind.Auto, null);
        ProvisioningJson json = ProvisioningJson.Default;
        switch (args)
        {
            case ["discover"]:
                await WriteAsync(await engine.DiscoverAsync(cancellationToken),
                    json.ImmutableArrayProvisioningInventoryItem);
                return 0;
            case ["plan", string requestPath]:
                ProvisioningRequest request = await ReadAsync(requestPath, json.ProvisioningRequest, cancellationToken);
                ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
                await WriteAsync(plan, json.ProvisioningPlan);
                await Console.Error.WriteLineAsync("Provisioning plan SHA-256: " +
                                                   ProvisioningEngine.ApprovalSha256(plan));
                return 0;
            case ["apply" or "reconcile", string planPath, "--plan-sha", string approval]:
                plan = await ReadAsync(planPath, json.ProvisioningPlan, cancellationToken);
                if (args[0] == "apply")
                {
                    ProvisioningResult result = await engine.ApplyAsync(plan, approval, cancellationToken);
                    await WriteAsync(result, json.ProvisioningResult);
                    return result.Binding is null ? 2 : 0;
                }

                ImmutableArray<ProvisioningOutcome> outcomes =
                    await engine.ReconcileAsync(plan, approval, cancellationToken);
                await WriteAsync(outcomes, json.ImmutableArrayProvisioningOutcome);
                return outcomes.All(outcome =>
                    outcome.Observation.State is ProvisioningState.AlreadySatisfied or ProvisioningState.Installed)
                    ? 0
                    : 2;
            default:
                throw new ArgumentException(Usage);
        }
    }

    private static async Task<int> ExecuteNativeAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args is ["verify-lock", string digest])
        {
            (_, _, string fingerprint) = await NativeToolchainProvisioning.BindLockAsync(digest, cancellationToken);
            await Console.Out.WriteLineAsync(fingerprint);
            return 0;
        }

        if (args.Length < 2)
        {
            throw new ArgumentException(Usage);
        }

        NativeToolchainOptions options = await ReadAsync(args[1], NativeToolchainJson.Default.NativeToolchainOptions,
            cancellationToken);
        NativeToolchainProvisioning provisioning = await NativeToolchainProvisioning.DiscoverAsync(options,
            await SourcesAsync(cancellationToken), cancellationToken);
        switch (args)
        {
            case ["plan", _]:
                ProvisioningPlan plan = await provisioning.PlanAsync(cancellationToken);
                await WriteAsync(plan, ProvisioningJson.Default.ProvisioningPlan);
                await Console.Error.WriteLineAsync("Provisioning plan SHA-256: " +
                                                   ProvisioningEngine.ApprovalSha256(plan));
                return 0;
            case ["verify", _]:
                (_, NativeToolchainVerification verification) =
                    await provisioning.VerifyInstalledAsync(cancellationToken);
                await WriteAsync(verification, NativeToolchainJson.Default.NativeToolchainVerification);
                return verification.Ready ? 0 : 2;
            case ["lock", _]:
                await WriteAsync(await provisioning.PublishLockAsync(cancellationToken),
                    NativeToolchainJson.Default.NativeToolchainLockReceipt);
                return 0;
            case ["apply" or "reconcile", _, string planPath, "--plan-sha", string approval]:
                plan = await ReadAsync(planPath, ProvisioningJson.Default.ProvisioningPlan, cancellationToken);
                if (args[0] == "apply")
                {
                    ProvisioningResult result = await provisioning.ApplyAsync(plan, approval, cancellationToken);
                    await WriteAsync(result, ProvisioningJson.Default.ProvisioningResult);
                    return result.Binding is null ? 2 : 0;
                }

                ImmutableArray<ProvisioningOutcome> outcomes =
                    await provisioning.ReconcileAsync(plan, approval, cancellationToken);
                await WriteAsync(outcomes, ProvisioningJson.Default.ImmutableArrayProvisioningOutcome);
                return outcomes.All(outcome =>
                    outcome.Observation.State is ProvisioningState.AlreadySatisfied or ProvisioningState.Installed)
                    ? 0
                    : 2;
            default:
                throw new ArgumentException(Usage);
        }
    }

    private static async Task<Dictionary<string, ArtifactSource>?> SourcesAsync(CancellationToken cancellationToken)
    {
        string? path = System.Environment.GetEnvironmentVariable("CMAKEWORKFLOW_ARTIFACT_SOURCES");
        return string.IsNullOrEmpty(path)
            ? null
            : await ReadAsync(path, ProvisioningJson.Default.DictionaryStringArtifactSource, cancellationToken);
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