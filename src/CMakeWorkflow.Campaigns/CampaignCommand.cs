using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.Campaigns.Mutation;
using CMakeWorkflow.Campaigns.WeakMemory;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Campaigns;

public static class CampaignCommand
{
    public static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args is ["recovery", "inspect" or "resume", string runDirectory, string trialId])
        {
            CampaignRecoveryRequest request = new(runDirectory, trialId);
            CampaignRecoveryStatus status = args[1] == "inspect"
                ? await CampaignService.InspectAsync(request, ct)
                : await CampaignService.ResumeAsync(request, ct);
            Console.WriteLine(JsonSerializer.Serialize(status, CampaignCompletionJson.Default.CampaignRecoveryStatus));
            return status.State == CampaignRecoveryState.InvalidEvidence ||
                   (args[1] == "resume" &&
                    (status.State != CampaignRecoveryState.Terminal || status.Reason is not null))
                ? 1
                : 0;
        }

        if (args.Length < 2)
        {
            throw new ArgumentException(
                "Usage: CMakeWorkflow dagflow <mutation run|weak-memory run|fuzz seed|fuzz run|fuzz triage|fuzz merge|recovery inspect|recovery resume> ...");
        }

        if (args is ["weak-memory", "storage", "plan", string weakRun, string weakPlan])
        {
            Console.WriteLine(await MutationStorageMigration.PlanAsync(weakRun, weakPlan, "weak-memory", ct));
            return 0;
        }

        if (args is
            [
                "weak-memory", "storage", "apply", string weakSource, string weakApprovalPlan,
                string weakApproval, string weakBackup, "--offline"
            ])
        {
            await MutationStorageMigration.ApplyAsync(weakSource, weakApprovalPlan, weakApproval, weakBackup,
                "weak-memory",
                point => CMake.Recovery.RecoveryFaults.HitAsync(point, null, ct), ct);
            return 0;
        }

        if (args is ["mutation", "storage", "plan", string mutationRun, string mutationPlan])
        {
            Console.WriteLine(await MutationStorageMigration.PlanAsync(mutationRun, mutationPlan, ct));
            return 0;
        }

        if (args is
            [
                "mutation", "storage", "apply", string mutationSource, string mutationApprovalPlan,
                string mutationApproval, string mutationBackup, "--offline"
            ])
        {
            await MutationStorageMigration.ApplyAsync(mutationSource, mutationApprovalPlan, mutationApproval,
                mutationBackup,
                point => CMake.Recovery.RecoveryFaults.HitAsync(point, null, ct), ct);
            return 0;
        }

        if (args is ["fuzz", "corpus-storage", "plan", string corpusRun, string corpusPlan])
        {
            Console.WriteLine(await FuzzCorpusStorageMigration.PlanAsync(corpusRun, corpusPlan, ct));
            return 0;
        }

        if (args is
            [
                "fuzz", "corpus-storage", "apply", string corpusSource, string corpusApprovalPlan,
                string corpusApproval, string corpusBackup, "--offline"
            ])
        {
            await FuzzCorpusStorageMigration.ApplyAsync(corpusSource, corpusApprovalPlan, corpusApproval, corpusBackup,
                point => CMake.Recovery.RecoveryFaults.HitAsync(point, null, ct), ct);
            return 0;
        }

        if (args is ["fuzz", "storage", "plan", string run, string plan])
        {
            Console.WriteLine(await FuzzStorageMigration.PlanAsync(run, plan, ct));
            return 0;
        }

        if (args is
            [
                "fuzz", "storage", "apply", string sourceRun, string approvedPlan, string approval, string backup,
                "--offline"
            ])
        {
            await FuzzStorageMigration.ApplyAsync(sourceRun, approvedPlan, approval, backup,
                point => CMake.Recovery.RecoveryFaults.HitAsync(point, null, ct), ct);
            return 0;
        }

        string[] allowed = (args[0], args[1]) switch
        {
            ("mutation", "run") =>
            [
                "--source-dir", "--suite", "--cxx", "--seed",
                "--cases", "--steps", "--timeout", "--report"
            ],
            ("weak-memory", "run") =>
            [
                "--source-dir", "--protocol", "--relacy",
                "--cxx", "--timeout", "--report", "--mutant"
            ],
            ("fuzz", "seed") => ["--source-dir", "--layer", "--output"],
            ("fuzz", "run") =>
            [
                "--build-dir", "--layer", "--backend", "--duration",
                "--timeout", "--corpus", "--results-dir", "--config", "--max-len", "--replay-only"
            ],
            ("fuzz", "triage") => ["--run-dir"],
            ("fuzz", "merge") => ["--run-dir", "--output", "--coverage"],
            _ => throw new ArgumentException($"Unknown DagFlow campaign: {args[0]} {args[1]}")
        };
        for (int index = 2; index < args.Length; index++)
        {
            string option = args[index];
            if (!allowed.Contains(option))
            {
                throw new ArgumentException($"Unknown option: {option}");
            }

            if (option is "--replay-only" or "--coverage")
            {
                continue;
            }

            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"{option} requires a value.");
            }

            index++;
        }

        string source = Option(args, "--source-dir") ?? Directory.GetCurrentDirectory();
        source = Path.GetFullPath(source);
        return (args[0], args[1]) switch
        {
            ("mutation", "run") => await CampaignService.MutationAsync(new MutationOptions(source,
                Option(args, "--suite") ?? "all", Option(args, "--cxx") ?? "c++",
                Option(args, "--seed") ?? "496833221358",
                Integer(args, "--cases", Option(args, "--suite") == "queue" ? 32 : 48),
                Integer(args, "--steps", Option(args, "--suite") == "queue" ? 36 : 48),
                Integer(args, "--timeout", Option(args, "--suite") == "queue" ? 20 : 30),
                Option(args, "--report")), ct),
            ("weak-memory", "run") => await CampaignService.WeakMemoryAsync(new WeakMemoryOptions(source,
                Option(args, "--protocol") ?? "all",
                Option(args, "--relacy") ?? throw new ArgumentException("--relacy is required."),
                Option(args, "--cxx") ?? "c++", Integer(args, "--timeout", 60),
                Option(args, "--report"), Option(args, "--mutant")), ct),
            ("fuzz", "seed") => await CampaignService.FuzzSeedAsync(new FuzzSeedOptions(
                Option(args, "--layer") ?? throw new ArgumentException("--layer is required."),
                Option(args, "--output") ?? Path.Combine(source, "fuzz/corpus")), ct),
            ("fuzz", "run") => await CampaignService.FuzzRunAsync(new FuzzRunOptions(
                Option(args, "--build-dir") ?? throw new ArgumentException("--build-dir is required."),
                Option(args, "--layer") ?? throw new ArgumentException("--layer is required."),
                Option(args, "--backend"), Option(args, "--corpus"),
                Option(args, "--results-dir") ?? "out/fuzz-runs", Option(args, "--config"),
                Integer(args, "--duration", 60), Integer(args, "--timeout", 15),
                Integer(args, "--max-len", 4096), args.Contains("--replay-only")), ct),
            ("fuzz", "triage") => await CampaignService.FuzzTriageAsync(new FuzzTriageOptions(
                Option(args, "--run-dir") ?? throw new ArgumentException("--run-dir is required.")), ct),
            ("fuzz", "merge") => await CampaignService.FuzzMergeAsync(new FuzzMergeOptions(
                Option(args, "--run-dir") ?? throw new ArgumentException("--run-dir is required."),
                Option(args, "--output"), args.Contains("--coverage")), ct),
            _ => throw new ArgumentException($"Unknown DagFlow campaign: {args[0]} {args[1]}")
        };
    }

    internal static async Task<int> RunWithCompletionAsync(string reportPath, string campaign,
        IReadOnlyDictionary<string, string?> definition, Func<CampaignTrialEvidence, Task<int>> execute)
    {
        reportPath = Path.GetFullPath(reportPath);
        string output = Path.GetDirectoryName(reportPath)!;
        string root = Path.Combine(output, CampaignTerminalEvidence.DirectoryName);
        string authority = Path.Combine(root, CampaignTerminalEvidence.FileName);
        string marker = Path.Combine(output, "campaign-completion.json");
        string lockPath = Path.Combine(root, ".lock");
        foreach (string path in new[]
                     { root, authority, authority + ".tmp", marker, marker + ".tmp", lockPath, reportPath })
        {
            ArtifactStoreFiles.RequireUnredirected(path);
        }

        _ = Directory.CreateDirectory(root);
        await using FileStream lease = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        File.Delete(authority);
        DurableByteWriter.SyncDeploymentDirectory(root);
        // A new invocation must never publish a completion for a previous report.
        File.Delete(reportPath);
        DurableByteWriter.SyncDeploymentDirectory(output);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        CampaignTrialEvidence trials = CampaignTrialEvidence.Begin(output, campaign, reportPath, definition);
        string status = "failed";

        try
        {
            int code = await execute(trials);
            status = code == 0 ? "succeeded" : "failed";
            return code;
        }
        catch (OperationCanceledException)
        {
            status = "canceled";
            throw;
        }
        finally
        {
            if (File.Exists(reportPath))
            {
                await using FileStream report = File.OpenRead(reportPath);
                CampaignTerminalEvidence terminal = new(campaign, Path.GetFileName(reportPath),
                    Convert.ToHexStringLower(await SHA256.HashDataAsync(report)), started, DateTimeOffset.UtcNow,
                    status);
                terminal = await trials.SealAsync(terminal);
                await DurableByteWriter.WriteAsync(authority, terminal.Encode(), CancellationToken.None);
                CampaignCompletion projection = new(2, terminal.Campaign, terminal.Report, terminal.ReportSha256,
                    terminal.StartedAt, terminal.FinishedAt, terminal.Status);
                await DurableByteWriter.WriteAsync(marker,
                    System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(projection,
                        CampaignCompletionJson.Default.CampaignCompletion) + "\n"), CancellationToken.None);
            }
        }
    }

    private static int Integer(string[] args, string name, int fallback) =>
        Option(args, name) is { } text
            ? int.TryParse(text, out int value)
                ? value
                : throw new ArgumentException($"{name} must be an integer.")
            : fallback;

    private static string? Option(string[] args, string name)
    {
        string? result = null;
        for (int index = 2; index < args.Length; index++)
        {
            if (args[index] != name)
            {
                continue;
            }

            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"{name} requires a value.");
            }

            result = args[index + 1];
        }

        return result;
    }
}