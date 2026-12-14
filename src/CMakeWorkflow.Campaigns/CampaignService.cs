using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.Campaigns.Mutation;
using CMakeWorkflow.Campaigns.WeakMemory;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Campaigns;

public static class CampaignService
{
    public static Task<CampaignRecoveryStatus> InspectAsync(CampaignRecoveryRequest request, CancellationToken ct,
        Action<string>? pathGuard = null) => CampaignRecovery.InspectAsync(request, pathGuard, ct);

    public static Task<CampaignRecoveryStatus> ResumeAsync(CampaignRecoveryRequest request, CancellationToken ct,
        Action<string>? pathGuard = null) => CampaignRecovery.ResumeAsync(request, pathGuard, ct);

    public static Task<int> MutationAsync(MutationOptions request, CancellationToken ct,
        Action<string>? pathGuard = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Suite) || string.IsNullOrWhiteSpace(request.Compiler)
                                                     || request.Cases is < 1 or > 100000 ||
                                                     request.Steps is < 1 or > 100000
                                                     || request.TimeoutSeconds is < 1 or > 86400)
        {
            throw new ArgumentException("Invalid mutation campaign options.");
        }

        string source = CampaignRecovery.Guard(Path.GetFullPath(request.SourceDirectory), pathGuard);
        string report = CampaignRecovery.Guard(Path.GetFullPath(request.ReportPath ?? Path.Combine(source,
                request.Suite == "queue" ? "out/queue-mutations/report.json" : "out/protocol-mutations/report.json")),
            pathGuard);
        return request.Suite != "queue"
            ? RunProtocolMutationAsync(request, source, report, pathGuard, ct)
            : RunQueueMutationAsync(request, source, report, pathGuard, ct);
    }

    private static async Task<int> RunQueueMutationAsync(MutationOptions request, string source, string report,
        Action<string>? guard,
        CancellationToken ct)
    {
        string text =
            await File.ReadAllTextAsync(
                CampaignRecovery.Guard(Path.Combine(source, "include/dagflow/detail/ring_mpmc.hpp"), guard), ct);
        QueueMutationDefinitionEvidence definition = new(source, request.Compiler, request.Seed, request.Cases,
            request.Steps, request.TimeoutSeconds, QueueMutationCampaign.CatalogSha256(),
            QueueMutationCampaign.SourceTextSha256(text));
        return await ExecuteQueueAsync(definition, text, report, null, guard, ct);
    }

    private static async Task<int> RunProtocolMutationAsync(MutationOptions request, string source, string report,
        Action<string>? guard,
        CancellationToken ct)
    {
        byte[] catalog = await MutationCampaign.ReadCatalogAsync(ct);
        MutationDefinitionEvidence definition = new(source, request.Suite, request.Compiler, request.Seed,
            request.Cases, request.Steps, request.TimeoutSeconds, MutationNativeRun.Hash(catalog));
        return await ExecuteMutationAsync(definition, catalog, report, null, guard, ct);
    }

    public static Task<int> WeakMemoryAsync(WeakMemoryOptions request, CancellationToken ct,
        Action<string>? pathGuard = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Protocol) || string.IsNullOrWhiteSpace(request.RelacyDirectory)
                                                        || string.IsNullOrWhiteSpace(request.Compiler) ||
                                                        request.TimeoutSeconds is < 1 or > 86400
                                                        || request.Mutant is { Length: 0 })
        {
            throw new ArgumentException("Invalid weak-memory campaign options.");
        }

        string source = CampaignRecovery.Guard(Path.GetFullPath(request.SourceDirectory), pathGuard);
        string report =
            CampaignRecovery.Guard(
                Path.GetFullPath(request.ReportPath ?? Path.Combine(source, "out/weak-memory/report.json")), pathGuard);
        string relacy = CampaignRecovery.Guard(Path.GetFullPath(request.RelacyDirectory), pathGuard);
        if (!File.Exists(Path.Combine(relacy, "relacy/relacy.hpp")))
        {
            throw new ArgumentException("--relacy must contain relacy/relacy.hpp.");
        }

        Dictionary<string, IReadOnlyList<RelacyVariant>> variants =
            WeakMemoryCampaign.Prepare(source, request.Protocol, request.Mutant);
        WeakMemoryDefinitionEvidence definition = new(source, request.Protocol, relacy, request.Compiler,
            request.TimeoutSeconds, request.Mutant, WeakMemoryCampaign.Plan(variants, request.Mutant));
        return ExecuteWeakMemoryAsync(definition, variants, report, null, pathGuard, ct);
    }

    internal static async Task<int> ContinueMutationAsync(object definition, string report,
        CampaignTrialEvidence.Snapshot existing, Action<string>? guard, CancellationToken ct)
    {
        switch (definition)
        {
            case QueueMutationDefinitionEvidence queue:
                _ = CampaignRecovery.Guard(queue.SourceDirectory, guard);
                string text = await File.ReadAllTextAsync(CampaignRecovery.Guard(
                    Path.Combine(queue.SourceDirectory, "include/dagflow/detail/ring_mpmc.hpp"), guard), ct);
                return await ExecuteQueueAsync(queue, text, report, existing, guard, ct);
            case MutationDefinitionEvidence mutation:
                return await ExecuteMutationAsync(mutation, await MutationCampaign.ReadCatalogAsync(ct), report,
                    existing, guard, ct);
            case WeakMemoryDefinitionEvidence weak:
                _ = CampaignRecovery.Guard(weak.SourceDirectory, guard);
                _ = CampaignRecovery.Guard(weak.RelacyDirectory, guard);
                Dictionary<string, IReadOnlyList<RelacyVariant>> variants = WeakMemoryCampaign.Prepare(
                    weak.SourceDirectory,
                    weak.Protocol, weak.Mutant);
                WeakMemoryDefinitionEvidence current = weak with
                {
                    Plan = WeakMemoryCampaign.Plan(variants, weak.Mutant)
                };
                return await ExecuteWeakMemoryAsync(current, variants, report, existing, guard, ct);
            default:
                throw new InvalidDataException("Unexpected campaign definition.");
        }
    }

    private static async Task<int> ExecuteQueueAsync(QueueMutationDefinitionEvidence definition, string text,
        string report,
        CampaignTrialEvidence.Snapshot? existing, Action<string>? guard, CancellationToken ct)
    {
        string source = definition.SourceDirectory;
        string inputs = await CampaignRecoveryInputs.FingerprintAsync(source, [definition.Compiler],
            [Path.Combine(source, "include"), Path.Combine(source, "tests")], null, guard, ct);
        QueueMutationObservations observations = new();
        return await MutationNativeRun.RunQueueAsync(report, definition, observations, trials =>
                QueueMutationCampaign.RunCoreAsync(definition, text, report, trials, observations, ct), ct,
            new(inputs, existing, guard));
    }

    private static async Task<int> ExecuteMutationAsync(MutationDefinitionEvidence definition, byte[] catalog,
        string report,
        CampaignTrialEvidence.Snapshot? existing, Action<string>? guard, CancellationToken ct)
    {
        string source = definition.SourceDirectory;
        string inputs = await CampaignRecoveryInputs.FingerprintAsync(source, [definition.Compiler],
            [Path.Combine(source, "include"), Path.Combine(source, "src"), Path.Combine(source, "tests")], null, guard,
            ct);
        MutationObservations observations = new();
        return await MutationNativeRun.RunAsync(report, definition, observations, trials =>
                MutationCampaign.RunCoreAsync(definition, catalog, report, trials, observations, ct), ct,
            new(inputs, existing, guard));
    }

    private static async Task<int> ExecuteWeakMemoryAsync(WeakMemoryDefinitionEvidence definition,
        Dictionary<string, IReadOnlyList<RelacyVariant>> variants, string report,
        CampaignTrialEvidence.Snapshot? existing,
        Action<string>? guard, CancellationToken ct)
    {
        string source = definition.SourceDirectory;
        Dictionary<string, string?> headers = variants.SelectMany(pair => pair.Value.Select(variant =>
                new KeyValuePair<string, string?>($"{pair.Key}/{variant.Name}", variant.Header)))
            .ToDictionary(StringComparer.Ordinal);
        string inputs = await CampaignRecoveryInputs.FingerprintAsync(source, ["git", definition.Compiler],
            [
                Path.Combine(source, "include"), Path.Combine(source, "src"), Path.Combine(source, "tests"),
                definition.RelacyDirectory
            ],
            headers, guard, ct);
        WeakMemoryObservations observations = new();
        return await MutationNativeRun.RunWeakMemoryAsync(report, definition, observations, trials =>
                WeakMemoryCampaign.RunCoreAsync(definition, report, variants, trials, observations, ct), ct,
            new(inputs, existing, guard));
    }

    public static Task<int> FuzzSeedAsync(FuzzSeedOptions request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return FuzzSeedCampaign.RunAsync(request.Layer, request.OutputDirectory, ct);
    }

    public static Task<int> FuzzRunAsync(FuzzRunOptions request, CancellationToken ct,
        Action<string>? onRunDirectory = null, Action<string>? pathGuard = null) =>
        FuzzRunCampaign.RunAsync(request, ct, onRunDirectory, pathGuard);

    public static Task<int> FuzzTriageAsync(FuzzTriageOptions request, CancellationToken ct,
        Action<string>? pathGuard = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return FuzzRunCampaign.TriageAsync(request.RunDirectory, ct, pathGuard);
    }

    public static Task<int> FuzzMergeAsync(FuzzMergeOptions request, CancellationToken ct,
        Action<string>? pathGuard = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return FuzzRunCampaign.MergeAsync(request.RunDirectory, request.OutputDirectory, request.Coverage, ct,
            pathGuard);
    }
}