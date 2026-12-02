using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core;
using CMakeWorkflow.CMake.Execution;

namespace CMakeWorkflow.Campaigns.Mutation;

public static class QueueMutationCampaign
{
    private static readonly (string Name, string Before, string After)[] Mutants =
    [
        ("discard-push-payload", "cell.value = std::forward<U>(value);", "cell.value = value_type{};"),
        ("discard-pop-payload", "value = std::move(cell.value);", "value = value_type{};"),
        ("lie-about-full-push", "} else if (difference < 0) {\n        return false;",
            "} else if (difference < 0) {\n        return true;"),
        ("lie-about-successful-pop", "cell.sequence.store(position + N, std::memory_order_release);\n    return true;",
            "cell.sequence.store(position + N, std::memory_order_release);\n    return false;")
    ];

    public static Task<int> RunAsync(string sourceRoot, string compiler, string seed,
        int cases, int steps, int timeoutSeconds, string reportPath, CancellationToken ct) =>
        CampaignService.MutationAsync(new(sourceRoot, "queue", compiler, seed, cases, steps, timeoutSeconds, reportPath), ct);

    internal static string CatalogSha256()
    {
        using MemoryStream bytes = new();
        using (BinaryWriter writer = new(bytes, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("cmwf-queue-mutation-catalog-v1");
            writer.Write(Mutants.Length);
            foreach ((string name, string before, string after) in Mutants)
            {
                writer.Write(name);
                writer.Write(before);
                writer.Write(after);
            }
        }
        return MutationNativeRun.Hash(bytes.ToArray());
    }

    internal static string SourceTextSha256(string source) => MutationNativeRun.Hash(Encoding.UTF8.GetBytes(source));

    internal static async Task<int> RunCoreAsync(QueueMutationDefinitionEvidence definition, string source,
        string reportPath, CampaignTrialEvidence trials, QueueMutationObservations observations, CancellationToken ct)
    {
        if (definition.CatalogSha256 != CatalogSha256() || definition.SourceTextSha256 != SourceTextSha256(source))
        {
            throw new InvalidDataException("Queue mutation inputs differ from their admitted definition.");
        }
        string sourceRoot = definition.SourceDirectory;
        string compiler = definition.Compiler;
        string seed = definition.Seed;
        int cases = definition.Cases;
        int steps = definition.Steps;
        int timeoutSeconds = definition.TimeoutSeconds;
        reportPath = Path.GetFullPath(reportPath);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        IEnumerable<(string, string)> variants = new[] { ("baseline", source) }.Concat(Mutants.Select(x =>
            (x.Name, Mutate(source, x.Name, x.Before, x.After))));
        string temporary = Path.Combine(Path.GetTempPath(), "dagflow-queue-mutations-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(temporary);
        try
        {
            foreach ((string? name, string? text) in variants)
            {
                string overlay = Path.Combine(temporary, name, "include/dagflow/detail");
                _ = Directory.CreateDirectory(overlay);
                await File.WriteAllTextAsync(Path.Combine(overlay, "ring_mpmc.hpp"), text, ct);
                string binary = Path.Combine(temporary, name, "history_tests");
                CommandResult build = await trials.RunAsync(compiler,
                    [
                        "-std=c++23", "-O0", "-pthread", "-I", Path.Combine(temporary, name, "include"),
                        "-I", Path.Combine(sourceRoot, "include"), "-I", Path.Combine(sourceRoot, "tests"),
                        Path.Combine(sourceRoot, "tests/concurrent_history_property_tests.cpp"), "-o", binary
                    ],
                    sourceRoot, TimeSpan.FromSeconds(90), null, ct);
                if (build.TimedOut || build.ExitCode != 0)
                {
                    observations.CompileFailure = new(name, build.ExitCode, build.TimedOut, build.Output);
                    await Console.Error.WriteLineAsync($"{name}: COMPILE_ERROR\n{build.Output}");
                    return 2;
                }

                CommandResult result = await trials.RunAsync(binary, [], sourceRoot,
                    TimeSpan.FromSeconds(timeoutSeconds), new Dictionary<string, string?>
                    {
                        ["DAGFLOW_PROPERTY_SEED"] = seed,
                        ["DAGFLOW_PROPERTY_CASES"] = cases.ToString(System.Globalization.CultureInfo.CurrentCulture),
                        ["DAGFLOW_PROPERTY_STEPS"] = steps.ToString(System.Globalization.CultureInfo.CurrentCulture)
                    }, ct);
                string status = result.TimedOut ? "TIMEOUT" : result.ExitCode == 0 ? "PASS" : "KILLED(assertion)";
                observations.Results.Add(new(name, status, result.Output));
                await File.WriteAllBytesAsync(reportPath, QueueMutationObservations.Project(definition, observations.Results), ct);
                Console.WriteLine($"{name}: {status}");
                if (name == "baseline" && status != "PASS")
                {
                    return 2;
                }
            }

            int killed = observations.Results.Count(x => x.Name != "baseline" && x.Status == "KILLED(assertion)");
            return observations.Results[0].Status == "PASS" && killed == Mutants.Length ? 0 : 1;
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    private static string ReplaceOnce(string source, string before, string after)
    {
        int index = source.IndexOf(before, StringComparison.Ordinal);
        return index < 0 || source.IndexOf(before, index + before.Length, StringComparison.Ordinal) >= 0
            ? throw new InvalidOperationException($"Expected one queue mutation anchor: {before}")
            : source[..index] + after + source[(index + before.Length)..];
    }

    private static string Mutate(string source, string name, string before, string after)
    {
        if (name != "lie-about-full-push")
        {
            return ReplaceOnce(source, before, after);
        }

        const string signature = "bool push_impl(U&& value) noexcept {";
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        return start < 0
            ? throw new InvalidOperationException("Queue push implementation not found.")
            : source[..start] + ReplaceOnce(source[start..], before, after);
    }
}