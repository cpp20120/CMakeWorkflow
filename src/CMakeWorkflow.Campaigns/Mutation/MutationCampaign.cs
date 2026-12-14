using System.Reflection;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core;
using CMakeWorkflow.CMake.Execution;

namespace CMakeWorkflow.Campaigns.Mutation;

public static class MutationCampaign
{
    private static readonly string[] ThreadingCompilerArguments =
    [
        "-pthread"
    ];

    private sealed record Mutant(string Unit, string Model, string Before, string After);

    public static Task<int> RunAsync(string sourceRoot, string suite,
        string compiler, string seed, int cases, int steps, int timeoutSeconds,
        string reportPath, CancellationToken ct) =>
        CampaignService.MutationAsync(new(sourceRoot, suite, compiler, seed, cases, steps, timeoutSeconds, reportPath),
            ct);

    internal static async Task<byte[]> ReadCatalogAsync(CancellationToken ct)
    {
        using Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(
                                    "CMakeWorkflow.Campaigns.Mutation.mutants.json")
                                ?? throw new IOException("Embedded mutation catalog is missing.");
        using MemoryStream bytes = new();
        await resource.CopyToAsync(bytes, ct);
        return bytes.ToArray();
    }

    internal static async Task<int> RunCoreAsync(MutationDefinitionEvidence definition, byte[] catalogBytes,
        string reportPath, CampaignTrialEvidence trials, MutationObservations observations, CancellationToken ct)
    {
        if (MutationNativeRun.Hash(catalogBytes) != definition.CatalogSha256)
        {
            throw new InvalidDataException("Mutation catalog differs from admitted identity.");
        }

        string sourceRoot = definition.SourceDirectory;
        string suite = definition.Suite;
        string compiler = definition.Compiler;
        string seed = definition.Seed;
        int cases = definition.Cases;
        int steps = definition.Steps;
        int timeoutSeconds = definition.TimeoutSeconds;
        using JsonDocument catalog = JsonDocument.Parse(catalogBytes);
        JsonElement root = catalog.RootElement;
        string[] runtime = [.. root.GetProperty("runtime").EnumerateArray().Select(x => x.GetString()!)];
        Dictionary<string, string> models = root.GetProperty("models").EnumerateObject()
            .ToDictionary(x => x.Name, x => x.Value.GetString()!);
        (string Name, Mutant Value)[] selected =
        [
            .. root.GetProperty("mutants").EnumerateObject()
                .Select(x => (x.Name, Value: new Mutant(
                    x.Value.GetProperty("unit").GetString()!,
                    x.Value.GetProperty("model").GetString()!,
                    x.Value.GetProperty("before").GetString()!,
                    x.Value.GetProperty("after").GetString()!)))
                .Where(x => suite == "all" || x.Name == suite ||
                            x.Name.StartsWith(suite + "-", StringComparison.Ordinal)
                            || x.Value.Model == suite)
        ];
        if (selected.Length == 0)
        {
            throw new ArgumentException($"Unknown mutation suite or mutant: {suite}");
        }

        sourceRoot = Path.GetFullPath(sourceRoot);
        if (!File.Exists(Path.Combine(sourceRoot, "include/dagflow/dagflow.hpp")))
        {
            throw new ArgumentException("--source-dir must point to a DagFlow source tree.");
        }

        reportPath = Path.GetFullPath(reportPath);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        string temporary = CampaignRecoveryInputs.Workspace(trials);
        string? failedBuildStep = null;
        try
        {
            string[] flags =
            [
                "-std=c++23", "-O0", "-g0", "-pthread", "-DDAGFLOW_STATIC",
                "-DDAGFLOW_FUZZ_HOOKS", "-I", Path.Combine(sourceRoot, "include"),
                "-I", Path.Combine(sourceRoot, "tests")
            ];
            Dictionary<string, string> objects = [];
            foreach (string? name in runtime)
            {
                string obj = Path.Combine(temporary, name + ".o");
                await Compile(Path.Combine(sourceRoot, "src", name + ".cpp"), obj, flags);
                objects[name] = obj;
            }

            Dictionary<string, string> tests = [];
            foreach (string? model in selected.Select(x => x.Value.Model).Distinct())
            {
                string obj = Path.Combine(temporary, model + ".o");
                await Compile(Path.Combine(sourceRoot, "tests", models[model]), obj, flags);
                tests[model] = obj;
                string binary = Path.Combine(temporary, "baseline-" + model);
                await Link(objects.Values, obj, binary);
                (string status, string output) = await Execute(binary);
                bool passed = status == "SURVIVED";
                observations.Baseline.Add(new(model, passed ? "PASS" : status, output));
                Console.WriteLine($"baseline/{model}: {(passed ? "PASS" : status)}");
                if (!passed)
                {
                    return 2;
                }
            }

            foreach ((string? name, Mutant? mutant) in selected)
            {
                int firstCommand = trials.Cursor;
                string status, output;
                try
                {
                    bool isHeader = mutant.Unit.StartsWith("include/", StringComparison.Ordinal);
                    string path = isHeader
                        ? Path.Combine(sourceRoot, mutant.Unit)
                        : Path.Combine(sourceRoot, "src", mutant.Unit + ".cpp");
                    string changed = ReplaceOnce(await File.ReadAllTextAsync(path, ct), mutant.Before, mutant.After);
                    Dictionary<string, string> changedObjects = new(objects);
                    string test = tests[mutant.Model];
                    if (isHeader)
                    {
                        string overlay = Path.Combine(temporary, name);
                        string changedPath = Path.Combine(overlay, mutant.Unit);
                        _ = Directory.CreateDirectory(Path.GetDirectoryName(changedPath)!);
                        await CampaignRecoveryInputs.PrepareSourceAsync(changedPath, changed, ct);
                        string[] overlayFlags = ["-I", Path.Combine(overlay, "include"), .. flags];
                        foreach (string? unit in runtime)
                        {
                            string obj = Path.Combine(overlay, unit + ".o");
                            await Compile(Path.Combine(sourceRoot, "src", unit + ".cpp"), obj, overlayFlags);
                            changedObjects[unit] = obj;
                        }

                        test = Path.Combine(overlay, "test.o");
                        await Compile(Path.Combine(sourceRoot, "tests", models[mutant.Model]), test, overlayFlags);
                    }
                    else
                    {
                        string changedPath = Path.Combine(temporary, name + ".cpp");
                        await CampaignRecoveryInputs.PrepareSourceAsync(changedPath, changed, ct);
                        string obj = Path.Combine(temporary, name + ".o");
                        await Compile(changedPath, obj, flags);
                        changedObjects[mutant.Unit] = obj;
                    }

                    string binary = Path.Combine(temporary, "run-" + name);
                    await Link(changedObjects.Values, test, binary);
                    (status, output) = await Execute(binary);
                }
                catch (InvalidOperationException error) when (!trials.HasPendingIntent)
                {
                    failedBuildStep = null;
                    status = "BUILD_ERROR";
                    output = error.Message;
                }

                observations.Mutants.Add(new(name, mutant.Model, mutant.Unit, status,
                    Math.Round(trials.ElapsedSince(firstCommand), 3), output));
                Console.WriteLine($"{name}: {status}");
            }

            int detected = observations.Mutants.Count(x => x.Status.StartsWith("KILLED(", StringComparison.Ordinal));
            Console.WriteLine(
                $"Protocol mutations: {detected}/{selected.Length} assertion-detected. Report: {reportPath}");
            return detected == selected.Length ? 0 : 1;

            async Task Compile(string source, string output, IEnumerable<string> options)
            {
                _ = Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                CommandResult result = await trials.RunProducingAsync(compiler,
                    options.Concat(["-c", source, "-o", output]), sourceRoot, TimeSpan.FromSeconds(120), output, ct);
                if (result.TimedOut || result.ExitCode != 0)
                {
                    failedBuildStep = "compile/" + Path.GetFileName(source);
                    throw new InvalidOperationException($"Compiling {source}: {Tail(result.Output, 3500)}");
                }
            }

            async Task Link(IEnumerable<string> units, string test, string output)
            {
                CommandResult result = await trials.RunProducingAsync(compiler,
                    ThreadingCompilerArguments.Concat(units).Concat([test, "-o", output]), sourceRoot,
                    TimeSpan.FromSeconds(80), output, ct);
                if (result.TimedOut || result.ExitCode != 0)
                {
                    failedBuildStep = "link/" + Path.GetFileName(output);
                    throw new InvalidOperationException($"Linking {output}: {Tail(result.Output, 3000)}");
                }
            }

            async Task<(string, string)> Execute(string binary)
            {
                Dictionary<string, string?> env = new()
                {
                    ["DAGFLOW_PROPERTY_SEED"] = seed,
                    ["DAGFLOW_PROPERTY_CASES"] = cases.ToString(System.Globalization.CultureInfo.CurrentCulture),
                    ["DAGFLOW_PROPERTY_STEPS"] = steps.ToString(System.Globalization.CultureInfo.CurrentCulture)
                };
                CommandResult result = await trials.RunAsync(binary, [], sourceRoot,
                    TimeSpan.FromSeconds(timeoutSeconds), env, ct);
                string output = result.Output;
                if (result.TimedOut || (result.ExitCode == 87 &&
                                        output.Contains("schedule timeout:", StringComparison.Ordinal)))
                {
                    return ("TIMEOUT", output);
                }

                if (result.ExitCode == 0)
                {
                    return ("SURVIVED", output);
                }

                if (result.ExitCode == 86 && output.Contains("schedule property failed:", StringComparison.Ordinal))
                {
                    return ("KILLED(schedule)", output);
                }

                if (output.Contains("property failed:", StringComparison.Ordinal))
                {
                    return ("KILLED(property)", output);
                }

                return ($"CRASH(exit={result.ExitCode})", output);
            }
        }
        catch (InvalidOperationException error) when (failedBuildStep is not null)
        {
            observations.Baseline.Add(new("build/" + failedBuildStep, "BUILD_ERROR", error.Message));
            await Console.Error.WriteLineAsync(error.Message);
            return 2;
        }
    }

    private static string ReplaceOnce(string source, string before, string after)
    {
        int first = source.IndexOf(before, StringComparison.Ordinal);
        return first < 0 || source.IndexOf(before, first + before.Length, StringComparison.Ordinal) >= 0
            ? throw new InvalidOperationException(
                $"Expected unique mutation anchor: {before[..Math.Min(90, before.Length)]}")
            : source[..first] + after + source[(first + before.Length)..];
    }

    private static string Tail(string text, int limit) => text.Length <= limit ? text : text[^limit..];
}