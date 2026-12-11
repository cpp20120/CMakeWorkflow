using System.Diagnostics;
using System.Text.Json;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Host.Tests.Execution;

internal static class NodeExecutionTests
{
    private static readonly string Hash = new('a', 64);

    internal static async Task RunAsync()
    {
        NativeGraphPreservesOperationAndPolicies();
        RestorePoliciesAreManagerSpecific();
        await ReportsPreserveAttemptsAndRejectContradictionsAsync();
        Console.WriteLine("PASS Node.js operation wire, manager restore policies, and report normalization");
    }

    private static void NativeGraphPreservesOperationAndPolicies()
    {
        NodeExecutionSpec spec = new("apps/library", Hash, NodeOperationKind.EntryPoint)
        {
            Entry = "entry.mjs",
            Cache = true,
            Inputs = [new("apps/library/package.json", Hash), new("apps/library/entry.mjs", Hash)],
            Artifacts = [new("bundle", "@run/bundle")]
        };
        NodeWorkflowDefinition definition = new([
            new("restore", spec with { Kind = NodeOperationKind.Restore, Cache = false, Entry = null, Artifacts = [] }),
            new("bundle", spec)
            {
                Dependencies = ["restore"],
                Arguments = ["two words", "a; b"],
                Resources = ["dist"],
                TimeoutSeconds = 36
            }
        ]);
        ProcessWorkflowManifest input = ProcessWorkflowDomain.ValidatePlan(ProcessWorkflowDomain.ParsePlan(
            JsonSerializer.SerializeToUtf8Bytes(definition, NodeWorkflowJson.Default.NodeWorkflowDefinition)), null);
        ProcessWorkflowManifest output = NativeProcessInput.Decode(NativeProcessInput.Encode(input, Hash), Hash);
        ProcessWorkflowNode item = output.Nodes[1];
        Check(item.Node is { Cache: true, Project: "apps/library", Entry: "entry.mjs" } node &&
              node.ToolchainLock == Hash && node.Artifacts.SequenceEqual(spec.Artifacts) &&
              node.Inputs.SequenceEqual(spec.Inputs) && item.Dependencies!.SequenceEqual(["restore"]) &&
              item.Arguments!.SequenceEqual(["two words", "a; b"]) && item.Resources!.SequenceEqual(["dist"]) &&
              item.TimeoutSeconds == 36, "Native graph failed to preserve the admitted step.");
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[0] with { Dependencies = ["bundle"] }, input.Nodes[1]
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = spec with { Artifacts = [new("escape", "@run/../../escape")] } }
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = spec with { Kind = NodeOperationKind.Test, Cache = false } }
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = spec with { Cache = false, Inputs = [spec.Inputs[0]] } }
        ]), null));
        NodeExecutionSpec external = spec with
        {
            Kind = NodeOperationKind.ExternalTest,
            Cache = false,
            Artifacts = [new("report", "@run/report.json", ReportFormat: NodeTestReportFormat.Structured)]
        };
        _ = ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = external }
        ]), null);
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = external with { Inputs = [spec.Inputs[0]] } }
        ]), null));
    }

    private static void RestorePoliciesAreManagerSpecific()
    {
        NodeExecutionSpec offline = new(".", Hash, NodeOperationKind.Restore);
        Check(NodePackageInvocations.Restore(NodeManagerFlavor.BundledNpm, offline)
            .SequenceEqual(["ci", "--ignore-scripts", "--offline"]), "npm restore arguments differ.");
        Check(NodePackageInvocations.Restore(NodeManagerFlavor.Pnpm, offline)
            .SequenceEqual(["install", "--frozen-lockfile", "--ignore-scripts", "--ignore-pnpmfile", "--offline"]), "pnpm restore arguments differ.");
        Check(NodePackageInvocations.Restore(NodeManagerFlavor.YarnClassic, offline)
            .SequenceEqual(["install", "--frozen-lockfile", "--non-interactive", "--ignore-scripts", "--offline"]), "Yarn Classic restore arguments differ.");
        Check(NodePackageInvocations.Restore(NodeManagerFlavor.YarnModern, offline)
            .SequenceEqual(["install", "--immutable", "--mode=skip-build"]), "Yarn Modern restore arguments differ.");
        ProcessStartInfo launch = new("node");
        NodePackageInvocations.Configure(launch, NodeManagerFlavor.YarnModern, offline, "cache", "session");
        Check(launch.Environment["YARN_ENABLE_NETWORK"] == "0" && launch.Environment["YARN_ENABLE_SCRIPTS"] == "0",
            "Yarn Modern requires network and lifecycle environment policy.");
    }

    private static async Task ReportsPreserveAttemptsAndRejectContradictionsAsync()
    {
        string file = Path.GetTempFileName();
        try
        {
            const string Playwright = """
                {"suites":[{"title":"root","suites":[{"title":"suite","specs":[{"title":"checks","file":"a.ts","line":2,
                "tests":[{"projectName":"desktop","results":[{"status":"failed","retry":0,"duration":250},
                {"status":"passed","retry":1,"duration":100}]}]}]}]}]}
                """;
            NodeTestEvidence result = JsonSerializer.Deserialize(await Normalize(Playwright, NodeTestReportFormat.PlaywrightJson),
                NodeWorkflowJson.Default.NodeTestEvidence)!;
            NodeTestCase[] tests = [.. result.Cases];
            Check(tests is [{ Attempt: 1, Outcome: NodeTestOutcome.Failed, DurationSeconds: 0.25, Line: 2 },
            { Attempt: 2, Outcome: NodeTestOutcome.Passed, DurationSeconds: 0.1 }] &&
                tests[0].Id == tests[1].Id && result.SourceSha256 == Hash &&
                NodeTestComparison.FailedCases(result).IsEmpty, "Retry evidence lost a prior failed attempt.");
            try
            {
                _ = await Normalize("""<testsuite name="suite"><testcase name="bad"><failure/></testcase></testsuite>""",
                    NodeTestReportFormat.JUnit);
                throw new UnreachableException("Contradictory successful test evidence was accepted.");
            }
            catch (InvalidDataException)
            {
                // A failed final attempt cannot substantiate a successful test process.
            }

            NodeCoverageEvidence coverage = JsonSerializer.Deserialize(await Normalize("SF:a.ts\nDA:5,0\nBRDA:5,0,1,-\nend_of_record\n",
                NodeTestReportFormat.Lcov), NodeWorkflowJson.Default.NodeCoverageEvidence)!;
            Check(coverage.Entries.Length == 2 && coverage.Entries[0] == new NodeCoverageEntry("a.ts", 5, 0) &&
                coverage.Entries[1] == new NodeCoverageEntry("a.ts", 5, null, "0:1"), "LCOV zero and missing counts must differ.");
        }
        finally
        {
            File.Delete(file);
        }

        async Task<byte[]> Normalize(string contents, NodeTestReportFormat format)
        {
            await File.WriteAllTextAsync(file, contents);
            return await NodeTestNormalization.NormalizeAsync(file, format, Hash, true, CancellationToken.None);
        }
    }

    private static void ExpectInvalid(Action action)
    {
        try
        {
            action();
            throw new UnreachableException("Invalid graph was accepted.");
        }
        catch (InvalidDataException)
        {
            // Expected from typed graph validation.
        }
    }

    private static void Check(bool valid, string message)
    {
        if (!valid)
        {
            throw new UnreachableException(message);
        }
    }
}
