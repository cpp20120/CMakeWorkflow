using System.Globalization;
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
        if (request.Suite != "queue")
        {
            return RunProtocolMutationAsync(request, source, report, ct);
        }
        Dictionary<string, string?> definition = new(StringComparer.Ordinal)
        {
            ["source"] = source,
            ["suite"] = request.Suite,
            ["compiler"] = request.Compiler,
            ["seed"] = request.Seed,
            ["cases"] = request.Cases.ToString(CultureInfo.InvariantCulture),
            ["steps"] = request.Steps.ToString(CultureInfo.InvariantCulture),
            ["timeoutSeconds"] = request.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)
        };
        return CampaignCommand.RunWithCompletionAsync(report, "mutation", definition, trials =>
            QueueMutationCampaign.RunCoreAsync(source, request.Compiler, request.Seed,
                request.Cases, request.Steps, request.TimeoutSeconds, report, trials, ct));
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
        Dictionary<string, string?> definition = new(StringComparer.Ordinal)
        {
            ["source"] = source,
            ["protocol"] = request.Protocol,
            ["relacy"] = relacy,
            ["compiler"] = request.Compiler,
            ["timeoutSeconds"] = request.TimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            ["mutant"] = request.Mutant
        };
        return CampaignCommand.RunWithCompletionAsync(report, "weak-memory", definition, trials =>
            WeakMemoryCampaign.RunCoreAsync(source, request.Protocol, relacy,
                request.Compiler, request.TimeoutSeconds, report, request.Mutant, trials, ct));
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