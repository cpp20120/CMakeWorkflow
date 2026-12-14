using CMakeWorkflow.Binary.Capnp;
using System.Text.RegularExpressions;
using CMakeWorkflow.Core;
using CMakeWorkflow.CMake.Execution;

namespace CMakeWorkflow.Campaigns.WeakMemory;

public static class WeakMemoryCampaign
{
    public static Task<int> RunAsync(string sourceRoot, string protocol,
        string relacyRoot, string compiler, int timeoutSeconds, string reportPath,
        string? mutant, CancellationToken ct) =>
        CampaignService.WeakMemoryAsync(
            new(sourceRoot, protocol, relacyRoot, compiler, timeoutSeconds, reportPath, mutant), ct);

    internal static Dictionary<string, IReadOnlyList<RelacyVariant>> Prepare(string sourceRoot, string protocol,
        string? mutant)
    {
        IReadOnlyDictionary<string, string[]> protocols = SourceCases.Sources;
        if (protocol != "all" && !protocols.ContainsKey(protocol))
        {
            throw new ArgumentException($"Unknown protocol: {protocol}");
        }

        SourceCases generator = new(sourceRoot);
        Dictionary<string, IReadOnlyList<RelacyVariant>> variants = protocols.Keys
            .Where(name => protocol == "all" || name == protocol)
            .ToDictionary(name => name, generator.Generate, StringComparer.Ordinal);
        return mutant is not null && !variants.Values.SelectMany(items => items)
            .Any(item => item.Name == mutant && mutant != "baseline")
            ? throw new ArgumentException($"Unknown mutant for protocol '{protocol}': {mutant}")
            : variants;
    }

    internal static IReadOnlyList<WeakMemoryPlannedCheck> Plan(
        Dictionary<string, IReadOnlyList<RelacyVariant>> variants, string? mutant) =>
    [
        .. variants.SelectMany(pair => pair.Value
            .Where(item => mutant is null || item.Name == "baseline" || item.Name == mutant)
            .SelectMany(item => item.Suites.Select(suite =>
                new WeakMemoryPlannedCheck($"{pair.Key}/{item.Name}/{suite.Name}", suite.Expected))))
    ];

    internal static async Task<int> RunCoreAsync(WeakMemoryDefinitionEvidence definition, string reportPath,
        Dictionary<string, IReadOnlyList<RelacyVariant>> variants, CampaignTrialEvidence trials,
        WeakMemoryObservations observations, CancellationToken ct)
    {
        string sourceRoot = definition.SourceDirectory;
        string protocol = definition.Protocol;
        string relacyRoot = definition.RelacyDirectory;
        string compiler = definition.Compiler;
        int timeoutSeconds = definition.TimeoutSeconds;
        string? mutant = definition.Mutant;
        if (timeoutSeconds < 1)
        {
            throw new ArgumentException("--timeout must be positive.");
        }

        sourceRoot = Path.GetFullPath(sourceRoot);
        relacyRoot = Path.GetFullPath(relacyRoot);
        reportPath = Path.GetFullPath(reportPath);
        if (!File.Exists(Path.Combine(relacyRoot, "relacy/relacy.hpp")))
        {
            throw new ArgumentException("--relacy must contain relacy/relacy.hpp.");
        }

        IReadOnlyDictionary<string, string[]> protocols = SourceCases.Sources;
        if (protocol != "all" && !protocols.ContainsKey(protocol))
        {
            throw new ArgumentException($"Unknown protocol: {protocol}");
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        string temporary = CampaignRecoveryInputs.Workspace(trials);
        try
        {
            CommandResult revision = await trials.RunAsync("git", ["-C", relacyRoot, "rev-parse", "HEAD"],
                sourceRoot, TimeSpan.FromSeconds(timeoutSeconds), null, ct);
            observations.RelacyRevision = revision.ExitCode == 0 ? revision.Output.Trim() : "unknown";
            CommandResult version = await trials.RunAsync(compiler, ["--version"], sourceRoot,
                TimeSpan.FromSeconds(timeoutSeconds), null, ct);
            observations.CompilerVersion = version.Output;
            foreach (string protocolName in variants.Keys)
            {
                IEnumerable<string> sourceFiles = protocols[protocolName].Concat([
                    $"tests/weak_memory/{protocolName}_relacy_tests.cpp",
                    "tests/weak_memory/model_support.hpp"
                ]).Concat(protocolName switch
                {
                    "parking" => ["tests/weak_memory/parking_fixture.hpp"],
                    "idle_accounting" => ["tests/weak_memory/idle_accounting_fixture.hpp"],
                    "shutdown" =>
                    [
                        "tests/weak_memory/idle_accounting_fixture.hpp",
                        "tests/weak_memory/shutdown_fixture.hpp"
                    ],
                    _ => Array.Empty<string>()
                }).Distinct(StringComparer.Ordinal);
                foreach (string? source in sourceFiles)
                {
                    string current = await CommandExecution.Sha256Async(Path.Combine(sourceRoot, source), ct);
                    observations.Sources[source] = current;
                }

                foreach (RelacyVariant? variant in variants[protocolName])
                {
                    string name = variant.Name;
                    if (mutant is not null && name != "baseline" && name != mutant)
                    {
                        continue;
                    }

                    string header = variant.Header;
                    string variantDirectory = Path.Combine(temporary, protocolName + "-" + name);
                    string source = Path.Combine(variantDirectory, protocolName + "_under_test.hpp");
                    _ = Directory.CreateDirectory(variantDirectory);
                    await CampaignRecoveryInputs.PrepareSourceAsync(source, header, ct);
                    string artifact = Path.Combine(Path.GetDirectoryName(reportPath)!, $"{protocolName}-{name}.hpp");
                    trials.RequirePath(artifact);
                    await File.WriteAllTextAsync(artifact, header, ct);
                    string binary = Path.Combine(variantDirectory, protocolName + "-" + name);
                    string test = Path.Combine(sourceRoot, "tests/weak_memory", protocolName + "_relacy_tests.cpp");
                    CommandResult build = await trials.RunProducingAsync(compiler,
                        [
                            "-std=c++23", "-O2", "-pthread", "-I", relacyRoot, "-I", variantDirectory,
                            "-I", Path.Combine(sourceRoot, "include"), "-I",
                            Path.Combine(sourceRoot, "tests/weak_memory"), test, "-o", binary
                        ],
                        sourceRoot, TimeSpan.FromSeconds(timeoutSeconds), binary, ct);
                    if (build.TimedOut || build.ExitCode != 0)
                    {
                        observations.BuildFailure = new($"{protocolName}/{name}", build.Output, build.TimedOut);
                        return 2;
                    }

                    foreach (RelacySuite suite in variant.Suites)
                    {
                        string suiteName = suite.Name;
                        string[] expected = suite.Expected;
                        CommandResult result = await trials.RunAsync(binary, [suiteName], sourceRoot,
                            TimeSpan.FromSeconds(timeoutSeconds), null, ct);
                        Match match = Regex.Match(result.Output,
                            $@"^WEAK_MEMORY_RESULT {Regex.Escape(suiteName)} (.+) executions=(\d+)$",
                            RegexOptions.Multiline);
                        Match config = Regex.Match(result.Output,
                            $@"^WEAK_MEMORY_CONFIG {Regex.Escape(suiteName)} search=(sched_full|sched_bound) context_bound=(\d+) depth=(\d+)$",
                            RegexOptions.Multiline);
                        string status = match.Success ? match.Groups[1].Value : "NO_CHECKER_RESULT";
                        int code = status switch
                        {
                            "SUCCESS" => 0,
                            "USER ASSERT FAILED" or "DATA RACE" => 86,
                            "DEADLOCK" => 87,
                            _ => -1
                        };
                        bool passed = !result.TimedOut && config.Success && expected.Contains(status)
                                      && result.ExitCode == code;
                        string kind = name == "baseline"
                            ? "baseline"
                            : expected.SequenceEqual(["SUCCESS"])
                                ? "survivor-control"
                                : "counterexample";
                        observations.Checks.Add(new($"{protocolName}/{name}/{suiteName}", kind, passed, status,
                            expected,
                            result.ExitCode,
                            match.Success
                                ? int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.CurrentCulture)
                                : null,
                            config.Success ? config.Groups[1].Value : null,
                            config.Success
                                ? int.Parse(config.Groups[2].Value, System.Globalization.CultureInfo.CurrentCulture)
                                : null,
                            config.Success
                                ? int.Parse(config.Groups[3].Value, System.Globalization.CultureInfo.CurrentCulture)
                                : null,
                            Path.GetFileName(artifact), result.Output, result.TimedOut));
                        Console.WriteLine(
                            $"{protocolName}/{name}/{suiteName}: {(passed ? "PASS" : "FAIL")} ({kind}: {status})");
                        if (!passed)
                        {
                            return 1;
                        }
                    }
                }
            }

            Console.WriteLine($"Report: {reportPath}");
            return 0;
        }
        catch (InvalidOperationException error) when (!trials.HasPendingIntent)
        {
            observations.InfrastructureError = error.Message;
            await Console.Error.WriteLineAsync(error.Message);
            return 2;
        }
    }
}