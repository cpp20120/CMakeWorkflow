using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.IntegrationTests.Support;
using static CMakeWorkflow.IntegrationTests.Support.TestHarness;

namespace CMakeWorkflow.IntegrationTests.Execution;

internal static class DotNetRunnerLiveTests
{
    internal static void Run(string workspace, string lockSha, Dictionary<string, string> environment)
    {
        foreach (string fixture in new[] { "nunit", "mtp", "mtp/Subject" })
        {
            CopyFixture("dotnet/" + fixture, Path.Combine(workspace, fixture));
        }

        const string nunit = "nunit/Tests.csproj";
        DotNetExecutionSpec nunitTest = Test(nunit, DotNetTestRunner.VSTest, nunit, "nunit/Tests.cs");
        string nunitOperation = Execute("nunit",
            new("restore", Restore(nunitTest)),
            new("all", nunitTest) { Dependencies = ["restore"] },
            new("filtered", nunitTest with { TestFilter = "FullyQualifiedName~SelectedCase", NoBuild = true })
            {
                Dependencies = ["all"]
            },
            new("list", nunitTest with { ListTests = true, NoBuild = true, Artifacts = [] })
            {
                Dependencies = ["filtered"]
            });
        NodeTestEvidence all = ReadTests(nunitOperation, "all");
        NodeTestEvidence filtered = ReadTests(nunitOperation, "filtered");
        VerifyOutcomes(all, "SelectedCase", "SkippedCase");
        Check(filtered.Cases is [NodeTestCase selected] && selected.Outcome == NodeTestOutcome.Passed &&
              selected.Id == all.Cases.Single(item => item.Outcome == NodeTestOutcome.Passed).Id,
            "VSTest filtering changed the identity of the selected NUnit case or executed additional tests.");
        Check(
            File.ReadAllText(DownloadArtifact(nunitOperation, "stdout:list"))
                .Contains("SelectedCase", StringComparison.Ordinal),
            "VSTest discovery did not report the NUnit case.");
        Pass(".NET NUnit VSTest discovery, results, stable test identity and filtered execution");

        const string mtp = "mtp/Tests.csproj";
        DotNetExecutionSpec mtpTest = Test(mtp, DotNetTestRunner.MicrosoftTestingPlatform, mtp, "mtp/Tests.cs",
            "mtp/global.json", "mtp/Subject/Subject.csproj", "mtp/Subject/Calculator.cs");
        bool exerciseCoverage = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
        DotNetExecutionSpec mtpRun = exerciseCoverage
            ? mtpTest with
            {
                Artifacts =
                [
                    .. mtpTest.Artifacts,
                    new("coverage", "@run/coverage.xml", ReportFormat: NodeTestReportFormat.Cobertura)
                ]
            }
            : mtpTest;
        string mtpOperation = Execute("mtp", new("restore", Restore(mtpTest)),
            new("test", mtpRun) { Dependencies = ["restore"] },
            new("list", mtpTest with { ListTests = true, NoBuild = true, Artifacts = [] }) { Dependencies = ["test"] });
        NodeTestEvidence managedTests = ReadTests(mtpOperation, "test");
        VerifyOutcomes(managedTests, "CoveredCode", "SkippedTest");
        Check(
            File.ReadAllText(DownloadArtifact(mtpOperation, "stdout:list"))
                .Contains("CoveredCode", StringComparison.Ordinal),
            "Microsoft.Testing.Platform discovery did not report the MSTest case.");
        Pass(".NET MSTest Microsoft.Testing.Platform discovery and TRX results");
        if (exerciseCoverage)
        {
            string rawCoverage = Download(mtpOperation, "test", "coverage");
            string normalizedCoverage = Download(mtpOperation, "test", "coverage.normalized");
            NodeCoverageEvidence coverage = JsonSerializer.Deserialize(File.ReadAllBytes(normalizedCoverage),
                NodeWorkflowJson.Default.NodeCoverageEvidence)!;
            NodeCoverageEntry[] subject =
                [.. coverage.Entries.Where(entry => entry.Source.EndsWith("Calculator.cs", StringComparison.Ordinal))];
            Check(coverage.SourceSha256 == Digest(rawCoverage) &&
                  subject.Count(entry => entry.Hits > 0) == 1 && subject.Count(entry => entry.Hits == 0) == 1,
                "The MTP coverage extension did not provide actual covered and uncovered lines with verified report provenance.");
            string history = Path.Combine(workspace, ".cmakeworkflow", "history.sqlite");
            JsonArray runs = JsonNode.Parse(Command(Cli, ["history", "runs", "--db", history, "--json"],
                environment: environment).StandardOutput)!.AsArray();
            JsonNode? run = runs.Single(item => S(item?["revision"]) == mtpOperation);
            JsonObject detail = J(Command(Cli, ["history", "show", S(run?["id"]), "--db", history, "--json"],
                environment: environment).StandardOutput);
            string coverageDigest = Digest(normalizedCoverage);
            Check(detail["artifacts"]!.AsArray().Any(item => S(item?["nodeId"]) == "test" &&
                                                             S(item?["type"]) == "coverage.normalized" &&
                                                             S(item?["sha256"]) == coverageDigest),
                "History did not index the normalized coverage artifact and its digest.");
            Pass(".NET Microsoft.Testing.Platform Cobertura acquisition, normalization and History");
        }

        string assembly = DotNetBuildOutput.Resolve(workspace, mtp, lockSha, environment);
        string applicationHost = Path.ChangeExtension(assembly, OperatingSystem.IsWindows() ? ".exe" : null);
        string applicationDirectory = Path.GetDirectoryName(Path.Combine(workspace, applicationHost))!;
        string externalResults = Path.Combine(workspace, "external-results");
        _ = Directory.CreateDirectory(externalResults);
        DotNetExecutionSpec external = new(".", lockSha, DotNetOperationKind.Test)
        {
            Entry = applicationHost,
            TestRunner = DotNetTestRunner.External,
            Inputs =
            [
                .. Directory.EnumerateFiles(applicationDirectory, "*", SearchOption.AllDirectories)
                    .Order(StringComparer.Ordinal).Select(path =>
                        Fingerprint(Path.GetRelativePath(workspace, path).Replace('\\', '/')))
            ],
            Artifacts = [new("results", "external-results/results.trx", ReportFormat: NodeTestReportFormat.Trx)]
        };
        string externalOperation = Execute("external",
            new("test", external)
            {
                Arguments =
                [
                    "--results-directory", externalResults, "--report-trx", "--report-trx-filename", "results.trx"
                ]
            },
            new("select", external with
            {
                Artifacts = [new("results", "external-results/selected.trx", ReportFormat: NodeTestReportFormat.Trx)]
            })
            {
                Dependencies = ["test"],
                Arguments =
                [
                    "--filter", "FullyQualifiedName=CMakeWorkflow.Fixture.Mtp.Tests.CoveredCode",
                    "--results-directory", externalResults, "--report-trx", "--report-trx-filename", "selected.trx"
                ]
            });
        VerifyOutcomes(ReadTests(externalOperation, "test"), "CoveredCode", "SkippedTest");
        NodeTestEvidence externalSelection = ReadTests(externalOperation, "select");
        Check(externalSelection.Cases is [NodeTestCase selectedExternal] &&
              selectedExternal.Outcome == NodeTestOutcome.Passed &&
              selectedExternal.Id == managedTests.Cases.Single(item => item.Outcome == NodeTestOutcome.Passed).Id,
            "The external apphost did not preserve the explicitly selected MSTest identity.");
        Pass(".NET external test apphost with real TRX evidence and explicit test selection");

        DotNetExecutionSpec Test(string project, DotNetTestRunner runner, params string[] inputs) =>
            new(project, lockSha, DotNetOperationKind.Test)
            {
                Configuration = "Release",
                Framework = "net10.0",
                Inputs = [.. inputs.Select(Fingerprint)],
                NoRestore = true,
                TestRunner = runner,
                Artifacts = [new("results", "@run/results.trx", ReportFormat: NodeTestReportFormat.Trx)]
            };

        static DotNetExecutionSpec Restore(DotNetExecutionSpec test) =>
            new(test.Project, test.ToolchainLock, DotNetOperationKind.Restore)
            {
                Configuration = test.Configuration,
                Inputs = test.Inputs
            };

        NodeExecutionInput Fingerprint(string path) => new(path, Digest(Path.Combine(workspace, path)));

        string Execute(string scenario, params DotNetWorkflowStep[] steps)
        {
            string request = "dotnet-runner-" + scenario;
            string manifest = Path.Combine(workspace, request + ".json");
            string output = Path.Combine(workspace, request);
            File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(new DotNetWorkflowDefinition([.. steps]),
                DotNetWorkflowJson.Default.DotNetWorkflowDefinition));
            CommandResult execution = Command(Cli, ["workflow", "dotnet", "run", workspace, manifest, output, request],
                timeoutSeconds: 300, environment: environment);
            AllSucceeded(J(execution.StandardOutput));
            return execution.StandardError.Split('\n').Select(line => line.Trim())
                .Single(line => line.StartsWith("Operation ", StringComparison.Ordinal))["Operation ".Length..];
        }

        string Download(string operation, string step, string artifact) =>
            DownloadArtifact(operation, $"output:{step}:{artifact}");

        string DownloadArtifact(string operation, string artifactId)
        {
            string target = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
            _ = Command(Cli, ["workflow", "dotnet", "artifacts", workspace, operation, artifactId, target],
                environment: environment);
            return target;
        }

        NodeTestEvidence ReadTests(string operation, string step)
        {
            string report = Download(operation, step, "results");
            NodeTestEvidence evidence = JsonSerializer.Deserialize(
                File.ReadAllBytes(Download(operation, step, "results.normalized")),
                NodeWorkflowJson.Default.NodeTestEvidence)!;
            Check(
                evidence.SourceSha256 == Digest(report) && evidence.ProcessSucceeded &&
                evidence.Format == NodeTestReportFormat.Trx,
                "Normalized test evidence lost its reported format, process outcome or raw report digest.");
            return evidence;
        }
    }

    private static void VerifyOutcomes(NodeTestEvidence evidence, string passed, string skipped)
    {
        Check(evidence.Cases.Length == 2 &&
              evidence.Cases.Any(item => item.Name.Contains(passed, StringComparison.Ordinal) &&
                                         item.Outcome == NodeTestOutcome.Passed &&
                                         item.Suite.Length > 0 && item.DurationSeconds is >= 0) &&
              evidence.Cases.Any(item =>
                  item.Name.Contains(skipped, StringComparison.Ordinal) && item.Outcome == NodeTestOutcome.Skipped),
            "The runner did not preserve the real passed and skipped test outcomes.");
    }

    private static string Digest(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
