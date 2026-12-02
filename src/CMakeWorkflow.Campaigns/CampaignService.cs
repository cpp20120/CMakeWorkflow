using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.Campaigns.Mutation;
using CMakeWorkflow.Campaigns.WeakMemory;

namespace CMakeWorkflow.Campaigns;

public static class CampaignService
{
    public static Task<int> MutationAsync(MutationOptions request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Suite) || string.IsNullOrWhiteSpace(request.Compiler)
                                                     || request.Cases is < 1 or > 100000 ||
                                                     request.Steps is < 1 or > 100000
                                                     || request.TimeoutSeconds is < 1 or > 86400)
        {
            throw new ArgumentException("Invalid mutation campaign options.");
        }

        string source = Path.GetFullPath(request.SourceDirectory);
        string report = Path.GetFullPath(request.ReportPath ?? Path.Combine(source,
            request.Suite == "queue" ? "out/queue-mutations/report.json" : "out/protocol-mutations/report.json"));
        return request.Suite != "queue"
            ? RunProtocolMutationAsync(request, source, report, ct)
            : RunQueueMutationAsync(request, source, report, ct);
    }

    private static async Task<int> RunQueueMutationAsync(MutationOptions request, string source, string report, CancellationToken ct)
    {
        string text = await File.ReadAllTextAsync(Path.Combine(source, "include/dagflow/detail/ring_mpmc.hpp"), ct);
        QueueMutationDefinitionEvidence definition = new(source, request.Compiler, request.Seed, request.Cases,
            request.Steps, request.TimeoutSeconds, QueueMutationCampaign.CatalogSha256(), QueueMutationCampaign.SourceTextSha256(text));
        QueueMutationObservations observations = new();
        return await MutationNativeRun.RunQueueAsync(report, definition, observations, trials =>
            QueueMutationCampaign.RunCoreAsync(definition, text, report, trials, observations, ct), ct);
    }

    private static async Task<int> RunProtocolMutationAsync(MutationOptions request, string source, string report, CancellationToken ct)
    {
        byte[] catalog = await MutationCampaign.ReadCatalogAsync(ct);
        MutationDefinitionEvidence definition = new(source, request.Suite, request.Compiler, request.Seed,
            request.Cases, request.Steps, request.TimeoutSeconds, MutationNativeRun.Hash(catalog));
        MutationObservations observations = new();
        return await MutationNativeRun.RunAsync(report, definition, observations, trials =>
            MutationCampaign.RunCoreAsync(definition, catalog, report, trials, observations, ct), ct);
    }

    public static Task<int> WeakMemoryAsync(WeakMemoryOptions request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Protocol) || string.IsNullOrWhiteSpace(request.RelacyDirectory)
                                                        || string.IsNullOrWhiteSpace(request.Compiler) ||
                                                        request.TimeoutSeconds is < 1 or > 86400
                                                        || request.Mutant is { Length: 0 })
        {
            throw new ArgumentException("Invalid weak-memory campaign options.");
        }

        string source = Path.GetFullPath(request.SourceDirectory);
        string report = Path.GetFullPath(request.ReportPath ?? Path.Combine(source, "out/weak-memory/report.json"));
        string relacy = Path.GetFullPath(request.RelacyDirectory);
        if (!File.Exists(Path.Combine(relacy, "relacy/relacy.hpp")))
        {
            throw new ArgumentException("--relacy must contain relacy/relacy.hpp.");
        }
        Dictionary<string, IReadOnlyList<RelacyVariant>> variants = WeakMemoryCampaign.Prepare(source, request.Protocol, request.Mutant);
        WeakMemoryDefinitionEvidence definition = new(source, request.Protocol, relacy, request.Compiler,
            request.TimeoutSeconds, request.Mutant, WeakMemoryCampaign.Plan(variants, request.Mutant));
        WeakMemoryObservations observations = new();
        return MutationNativeRun.RunWeakMemoryAsync(report, definition, observations, trials =>
            WeakMemoryCampaign.RunCoreAsync(definition, report, variants, trials, observations, ct), ct);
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
        return FuzzRunCampaign.MergeAsync(request.RunDirectory, request.OutputDirectory, request.Coverage, ct, pathGuard);
    }
}