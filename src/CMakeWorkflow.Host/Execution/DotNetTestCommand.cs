using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

internal static class DotNetTestCommand
{
    internal static async Task<DotNetTestRunner> ResolveRunnerAsync(string project, string sdkVersion,
        DotNetTestRunner requested, WorkspaceReadPaths paths, CancellationToken ct)
    {
        DotNetTestRunner active = DotNetTestRunner.VSTest;
        if (Version.TryParse(sdkVersion, out Version? version) && version.Major >= 10)
        {
            // The .NET SDK uses the nearest global.json from the test process working directory.
            for (string? directory = Path.GetDirectoryName(project);
                 directory is not null;
                 directory = Path.GetDirectoryName(directory))
            {
                ct.ThrowIfCancellationRequested();
                string candidate = Path.Combine(directory, "global.json");
                if (!File.Exists(candidate))
                {
                    continue;
                }

                string configuration = paths.Require(candidate);
                paths.Read(configuration);
                active = await ReadRunnerAsync(configuration, ct);
                break;
            }
        }

        return requested == DotNetTestRunner.Auto || requested == active
            ? active
            : throw new InvalidDataException(
                $"The admitted SDK selects {active}, but the .NET test step requires {requested}. " +
                "Set test.runner in the effective global.json for this project and use .NET 10 or later for Microsoft.Testing.Platform.");
    }

    internal static void AddEvidenceArguments(List<string> args, DotNetExecutionSpec spec,
        DotNetTestRunner runner, string? trxPath, string? coberturaPath = null)
    {
        if (runner == DotNetTestRunner.MicrosoftTestingPlatform && spec.TestFilter is not null)
        {
            throw new InvalidDataException(
                "TestFilter uses VSTest filter syntax. Configure Microsoft.Testing.Platform filters in the test project, using the test framework's own options.");
        }

        if (spec.TestFilter is { } filter)
        {
            args.AddRange(["--filter", filter]);
        }

        if (spec.ListTests)
        {
            args.Add("--list-tests");
        }

        if (coberturaPath is not null)
        {
            if (runner != DotNetTestRunner.MicrosoftTestingPlatform || spec.ListTests || spec.Framework is null ||
                Path.GetExtension(spec.Project).ToUpperInvariant() is not (".CSPROJ" or ".FSPROJ" or ".VBPROJ"))
            {
                throw new InvalidDataException(
                    "Automatic Cobertura collection requires Microsoft.Testing.Platform, a single test project, an explicit target framework, and an executed test run. The project must register Microsoft's CodeCoverage extension.");
            }

            args.AddRange(["--coverage", "--coverage-output", coberturaPath, "--coverage-output-format", "cobertura"]);
        }

        if (trxPath is not null)
        {
            args.AddRange(["--results-directory", Path.GetDirectoryName(trxPath)!]);
            string filename = Path.GetFileName(trxPath);
            if (runner == DotNetTestRunner.MicrosoftTestingPlatform)
            {
                args.AddRange(["--report-trx", "--report-trx-filename", filename]);
            }
            else
            {
                args.AddRange(["--logger", "trx;LogFileName=" + filename]);
            }
        }
    }

    private static async Task<DotNetTestRunner> ReadRunnerAsync(string configuration, CancellationToken ct)
    {
        await using FileStream stream = File.OpenRead(configuration);
        try
        {
            using JsonDocument document = await JsonDocument.ParseAsync(stream,
                new() { CommentHandling = JsonCommentHandling.Skip, AllowDuplicateProperties = false }, ct);
            JsonElement runner = ReadOptionalProperty(ReadOptionalProperty(document.RootElement, "test"), "runner");
            if (runner.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return DotNetTestRunner.VSTest;
            }

            string value = runner.ValueKind == JsonValueKind.String
                ? runner.GetString()!
                : throw new InvalidDataException("The effective global.json must specify test.runner as a string.");
            return value.ToUpperInvariant() switch
            {
                "VSTEST" => DotNetTestRunner.VSTest,
                "MICROSOFT.TESTING.PLATFORM" => DotNetTestRunner.MicrosoftTestingPlatform,
                _ => throw new InvalidDataException(
                    "The effective global.json test.runner must be VSTest or Microsoft.Testing.Platform.")
            };
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException(
                "The effective global.json could not be parsed to select the .NET test runner.", error);
        }
    }

    private static JsonElement ReadOptionalProperty(JsonElement element, string propertyName) =>
        element.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
        element.TryGetProperty(propertyName, out JsonElement property)
            ? property
            : default;
}