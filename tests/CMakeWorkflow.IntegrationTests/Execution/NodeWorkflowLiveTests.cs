using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CMakeWorkflow.IntegrationTests.Support;
using static CMakeWorkflow.IntegrationTests.Support.TestHarness;

namespace CMakeWorkflow.IntegrationTests.Execution;

internal static class NodeWorkflowLiveTests
{
    internal static void Run()
    {
        using TempTree temp = new();
        string workspace = temp.Path;
        string toolStore = Environment.GetEnvironmentVariable("CMWF_LIVE_NODE_STORE") ??
                           Path.Combine(workspace, "managed-tools");
        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["CMAKEWORKFLOW_TOOL_STORE"] = toolStore,
            ["CMAKEWORKFLOW_WORKSPACE_CATALOG"] = Path.Combine(workspace, "catalog"),
            ["CMAKEWORKFLOW_ARTIFACT_CAS"] = Path.Combine(workspace, "cas"),
            ["CMAKEWORKFLOW_TRUST_DECLARED_NODE_CACHE"] = "1"
        };

        string fixtures = Path.Combine(Root, "tests", "fixtures", "node-ecosystems", "execution");
        foreach (string file in Directory.EnumerateFiles(fixtures))
        {
            File.Copy(file, Path.Combine(workspace, Path.GetFileName(file)));
        }

        string? existing = Environment.GetEnvironmentVariable("CMWF_LIVE_NODE_LOCK");
        string lockHash = existing ?? Provision();
        string planPath = Path.Combine(workspace, "workflow.json");
        JsonObject[] inputs =
        [
            .. Directory.EnumerateFiles(fixtures).Select(Path.GetFileName).Order(StringComparer.Ordinal)
                .Select(name => new JsonObject
                {
                    ["path"] = name,
                    ["sha256"] =
                        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(workspace, name!))))
                })
        ];
        VerifyStandaloneWorkflow();
        VerifyExternalRunnerAndCache();
        VerifyFaultEvidence();

        string Provision()
        {
            JsonObject created = Invoke([
                "workspace", "create", "node-execution", "--tenant", Guid.NewGuid().ToString("D"),
                "--owner", Guid.NewGuid().ToString("D"), "--operation", Guid.NewGuid().ToString("D")
            ]);
            string id = S(created["workspace"]?["id"]);
            string hash = S(Invoke(["tooling", "node", "plan", id, workspace, ".", "--json"])["selectionSha256"]);
            return S(Invoke(
                ["tooling", "node", "setup", id, workspace, ".", "--yes", "--selection-sha", hash, "--json"])[
                "lockSha256"]);
        }

        void VerifyStandaloneWorkflow()
        {
            JsonObject workflow = Manifest(
                Step("restore", "Restore"),
                Step("build", "Build", after: ["restore"], artifact: Output("bundle", "@run/bundle.js")),
                Step("test", "Test", after: ["build"], artifact: Output("results", "@run/test.xml", "JUnit")),
                Step("package", "Package", after: ["test"],
                    artifact: Output("tarball", "pack/cmwf-execution-fixture-1.0.0.tgz")));
            _ = Write(planPath, workflow.ToJsonString());
            _ = Invoke(["workflow", "node", "plan", workspace, planPath]);
            (JsonObject report, string operation) = Execute(workflow, "standalone");
            Check(
                S(report["status"]) == "succeeded" &&
                report["nodes"]!.AsArray().All(node => S(node?["status"]) == "succeeded"),
                "Restore, build, Node test and npm package must succeed.");
            string normalized = Download(operation, "output:test:results.normalized", "normalized.json");
            JsonObject evidence = J(File.ReadAllText(normalized));
            Check(S(evidence["cases"]!.AsArray().Single()?["outcome"]) == "Passed",
                "Node test results were not normalized.");
            string package = Download(operation, "output:package:tarball", "verified-package.tgz");
            Check(new FileInfo(package).Length > 0, "npm archive was not published.");
            string database = Path.Combine(workspace, ".cmakeworkflow", "history.sqlite");
            JsonArray runs =
                JsonNode.Parse(Command(Cli, ["history", "runs", "--db", database, "--json"], environment: env)
                        .StandardOutput)!
                    .AsArray();
            Check(runs.Any(run => S(run?["workflow"]) == "nodejs" && S(run?["status"]) == "succeeded"),
                "The Node workflow is missing from existing History.");
            Pass(nameof(VerifyStandaloneWorkflow));
        }

        void VerifyExternalRunnerAndCache()
        {
            JsonObject workflow = Manifest(
                Step("discovery", "EntryPoint", "runner.ts", ["discover"],
                    artifact: Output("discovery", "@run/discovery.json", "Discovery")),
                Step("shard", "ExternalTest", "runner.ts", ["run", "--suite", "editor", "--shard", "1/2"],
                    ["discovery"], Output("results", "@run/results.json", "Structured"),
                    Output("attachment", "@run/attachment.json")));
            (_, string operation) = Execute(workflow, "external");
            JsonObject selection =
                J(File.ReadAllText(Download(operation, "output:discovery:discovery.normalized", "selection.json")));
            JsonObject evidence =
                J(File.ReadAllText(Download(operation, "output:shard:results.normalized", "shard-results.json")));
            Check(selection["selectShard"]!.GetValue<bool>() && selection["tests"]!.AsArray().Count == 4 &&
                  S(evidence["cases"]!.AsArray().Single()?["id"]) == "editor.open" &&
                  File.Exists(Download(operation, "output:shard:attachment", "attachment.json")),
                "Runner selection and attachment evidence differ.");

            JsonObject build = Step("cached", "EntryPoint", "build.mjs", artifact: Output("bundle", "@run/bundle.js"));
            build["node"]!["cache"] = true;
            (JsonObject first, _) = Execute(Manifest(build), "cache-miss");
            (JsonObject second, _) = Execute(Manifest(build), "cache-hit");
            Check(first["nodes"]![0]!["actionCacheKey"] is null &&
                  S(second["nodes"]![0]!["actionCacheKey"]).Length == 64 &&
                  S(first["nodes"]![0]!["artifacts"]![0]!["sha256"]) ==
                  S(second["nodes"]![0]!["artifacts"]![0]!["sha256"]), "CAS hit changed output or lacked evidence.");
            Pass(nameof(VerifyExternalRunnerAndCache));
        }

        void VerifyFaultEvidence()
        {
            JsonObject missing = Step("missing", "EntryPoint", "build.mjs",
                artifact: Output("missing", "@run/missing.js"));
            (JsonObject missingReport, _) = Execute(Manifest(missing), "missing", 1);
            Check(S(missingReport["nodes"]![0]!["error"]).Contains("missing", StringComparison.OrdinalIgnoreCase),
                "A successful process must fail when a required output is missing.");
            JsonObject hang = Step("hang", "ExternalTest", "runner.ts", ["run", "--mode", "hang"],
                artifact: Output("results", "@run/results.json", "Structured"));
            hang["timeoutSeconds"] = 3;
            (JsonObject timedOut, _) = Execute(Manifest(hang), "timeout", 1);
            Check(S(timedOut["nodes"]![0]!["error"]).Contains("Timed out", StringComparison.Ordinal),
                "Timeout evidence is missing.");
            JsonObject crash = Step("crash", "ExternalTest", "runner.ts", ["run", "--mode", "crash"],
                artifact: Output("results", "@run/results.json", "Structured"));
            (JsonObject crashed, _) = Execute(Manifest(crash), "crash", 1);
            Check(
                crashed["nodes"]![0]!["exitCode"]!.GetValue<int>() == 71 &&
                crashed["nodes"]![0]!["artifacts"]!.AsArray().Count == 0,
                "A runner crash must not invent per-case evidence.");
            File.AppendAllText(Path.Combine(workspace, "build.mjs"), "\n// drift\n");
            (JsonObject drift, _) = Execute(Manifest(Step("drift", "EntryPoint", "build.mjs")), "drift", 1);
            Check(S(drift["nodes"]![0]!["error"])
                      .Contains("changed after planning", StringComparison.OrdinalIgnoreCase) &&
                  drift["nodes"]![0]!["exitCode"] is null, "Configuration drift must refuse before process launch.");
            Pass(nameof(VerifyFaultEvidence));
        }

        JsonObject Step(string id, string kind, string? entry = null, string[]? args = null, string[]? after = null,
            JsonObject? artifact = null, JsonObject? attachment = null)
        {
            JsonArray outputs = [];
            if (artifact is not null)
            {
                outputs.Add(artifact);
            }

            if (attachment is not null)
            {
                outputs.Add(attachment);
            }

            JsonArray arguments = [.. (args ?? []).Select(value => (JsonNode?)value)];
            JsonArray dependencies = [.. (after ?? []).Select(value => (JsonNode?)value)];
            JsonArray fingerprints = [.. inputs.Select(input => input.DeepClone())];
            return new()
            {
                ["id"] = id,
                ["arguments"] = arguments,
                ["dependencies"] = dependencies,
                ["timeoutSeconds"] = 60,
                ["node"] = new JsonObject
                {
                    ["project"] = ".",
                    ["toolchainLock"] = lockHash,
                    ["kind"] = kind,
                    ["entry"] = entry,
                    ["inputs"] = fingerprints,
                    ["artifacts"] = outputs
                }
            };
        }

        (JsonObject Report, string Operation) Execute(JsonObject workflow, string name, int expected = 0)
        {
            _ = Write(planPath, workflow.ToJsonString());
            string runDirectory = Path.Combine(workspace, "run-" + name);
            CommandResult result;
            try
            {
                result = Command(Cli, [
                    "workflow", "node", "run", workspace, planPath,
                    runDirectory, name
                ], expected, timeoutSeconds: 180, environment: env);
            }
            catch
            {
                if (Directory.Exists(runDirectory))
                {
                    foreach (string log in Directory
                                 .EnumerateFiles(runDirectory, "process_*.log", SearchOption.AllDirectories)
                                 .Order(StringComparer.Ordinal))
                    {
                        Console.Error.WriteLine($"=== {log} ===");
                        Console.Error.WriteLine(File.ReadAllText(log));
                    }
                }

                throw;
            }

            const string Prefix = "Operation ";
            string id = result.StandardError.Split('\n')
                .Single(line => line.StartsWith(Prefix, StringComparison.Ordinal))[Prefix.Length..].Trim();
            return (J(result.StandardOutput), id);
        }

        JsonObject Invoke(string[] arguments) =>
            J(Command(Cli, arguments, timeoutSeconds: 700, environment: env).StandardOutput);

        string Download(string operation, string artifact, string name)
        {
            string target = Path.Combine(workspace, name);
            _ = Command(Cli, ["workflow", "node", "artifacts", workspace, operation, artifact, target],
                environment: env);
            return target;
        }
    }

    private static JsonObject Manifest(params JsonObject[] steps) => new()
    {
        ["schemaVersion"] = 1,
        ["domain"] = "process",
        ["nodes"] = new JsonArray(steps.Select(step => step.DeepClone()).ToArray())
    };

    private static JsonObject Output(string name, string file, string? format = null) => new()
    {
        ["name"] = name,
        ["path"] = file,
        ["reportFormat"] = format
    };
}