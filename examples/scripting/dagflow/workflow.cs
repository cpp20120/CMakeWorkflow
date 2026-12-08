#:package CMakeWorkflow.Scripting@0.1.0-script.1
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Scripting;


// The manifest base is DagFlow/workflows, not this script's directory.
// See README.md for source provenance and commands.
Dictionary<string, Func<WorkflowManifest>> workflows = new(StringComparer.Ordinal)
{
    ["tests-managed"] = () => UnitTests("tests-managed", "core", "core", "Release", "../out/build/core", 900),
    ["tests-adopt"] = () => UnitTests("tests-adopt", "core", null, "Release", "../out/build/core", 900),
    ["validation-asan"] = () => UnitTests("validation-asan", "asan", "check-asan", "Debug",
        "../out/workflow-builds/asan", 1200, new() { ["ASAN_OPTIONS"] = "detect_leaks=0:halt_on_error=1", ["UBSAN_OPTIONS"] = "halt_on_error=1:print_stacktrace=1" }),
    ["validation-tsan"] = () => UnitTests("validation-tsan", "tsan", "check-tsan", "Debug",
        "../out/workflow-builds/tsan", 1200, new() { ["TSAN_OPTIONS"] = "halt_on_error=1" }),
    ["validation-models"] = Models,
    ["validation-adversarial"] = Adversarial,
    ["validation-contention"] = Contention,
    ["validation-fuzz-smoke"] = FuzzSmoke,
    ["validation-fuzz-campaign"] = FuzzCampaign,
    ["validation-fuzz-layers"] = FuzzLayers,
    ["validation-fuzz-evidence"] = FuzzEvidence,
    ["validation-build-package"] = BuildPackage,
    ["validation-cross-build"] = CrossBuild,
    ["validation-variants"] = Variants,
    ["validation-pgo"] = Pgo,
    ["validation-docs-adopt"] = Docs,
    ["validation-runtime-load"] = RuntimeLoad,
    ["dagflow-linux"] = () => Platform(windows: false),
    ["dagflow-windows"] = () => Platform(windows: true),
    ["dagflow-research-linux"] = Research,
    ["dagflow-profile-linux"] = () => Profile(windows: false),
    ["dagflow-profile-windows"] = () => Profile(windows: true),
    ["profile-main-o3-lto-linux"] = O3LtoProfile,
    ["benchmarks-smoke"] = BenchmarkSmoke,
    ["benchmarks-campaign"] = BenchmarkCampaign,
    ["benchmarks-extended"] = BenchmarkExtended,
    ["benchmarks-github-adopt"] = GithubBenchmark,
    ["benchmarks-prepare-pair"] = PreparePair,
    ["history-quick-benchmark"] = HistoryBenchmark,
    ["runtime-regression-evidence"] = RegressionEvidence
};

if (args is ["--list"])
{
    foreach (string name in workflows.Keys.Order(StringComparer.Ordinal)) Console.WriteLine(name);
    return 0;
}

if (args is ["--verify", string sourceDirectory])
{
    // Verification is offline authoring only: no configure, build or Host dispatch.
    string directory = Path.Combine(Path.GetFullPath(sourceDirectory), "workflows");
    int failures = 0;
    foreach (var (name, create) in workflows)
    {
        string path = Path.Combine(directory, name + ".json");
        WorkflowDocument? expected = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path),
            WorkflowDefinitionJson.Default.WorkflowDocument);
        WorkflowManifest actual = create();
        bool equal = expected is not null && JsonNode.DeepEquals(Normalize(expected), Normalize(actual.ToDefinition()));
        bool deterministic = actual.Sha256 == create().Sha256;
        if (!equal || !deterministic)
        {
            await Console.Error.WriteLineAsync($"FAIL {name}: equivalent={equal}, deterministic={deterministic}");
            failures++;
        }
        else Console.WriteLine($"PASS {name}: {actual.Sha256}");
    }
    Console.WriteLine($"{workflows.Count - failures}/{workflows.Count} equivalent and deterministic");
    return failures == 0 ? 0 : 1;
}

if (args is ["--save", string selected, string dagflow] && workflows.TryGetValue(selected, out var save))
{
    var manifest = save();
    Console.WriteLine(await manifest.SaveAsync(Path.Combine(Path.GetFullPath(dagflow), "workflows")));
    return 0;
}

if (args is [string workflowName] && workflows.TryGetValue(workflowName, out var createWorkflow))
    return await WorkflowScript.ExportAsync(createWorkflow());

await Console.Error.WriteLineAsync("Usage: workflow.cs NAME | --list | --verify DAGFLOW_ROOT | --save NAME DAGFLOW_ROOT");
return 2;

// Compare semantic declarations, not JSON formatting or traversal order. The SDK
// requires artifact producers as typed prerequisites, whereas the source manifests
// may express that edge only through inputs[].from.
static JsonNode? Normalize(WorkflowDocument document)
{
    document.Nodes = [.. document.Nodes.OrderBy(n => n.Id, StringComparer.Ordinal)];
    foreach (var node in document.Nodes)
    {
        IEnumerable<string> edges = node.DependsOn.Concat(node.Inputs.Select(i => i.From).OfType<string>());
        if (node.From is { } source) edges = edges.Append(source);
        node.DependsOn = [.. edges.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }
    return JsonSerializer.SerializeToNode(document, WorkflowDefinitionJson.Default.WorkflowDocument);
}

// Reusable fragments keep source/build identity and scheduling policy explicit.
static ContextRef Native(Workflow w, string id, string? preset, string configuration = "Release",
    string? buildDirectory = null, string sourceDirectory = "..") =>
    w.Context(id, buildDirectory ?? "../out/build/" + preset, c =>
    {
        c.SourceDirectory = sourceDirectory;
        c.ConfigurePreset = preset;
        c.Configuration = configuration;
        c.Mode = preset is null ? "adopt" : "managed";
        c.ProvenancePolicy = preset is null ? "allowUnverified" : "strict";
    });

static Action<WorkflowNode> Timeout(double seconds) => n => n.TimeoutSeconds = seconds;

static NodeRef Configure(WorkflowScope s, ContextRef context, double seconds = 1800) =>
    s.Workflow.Configure(s.Id("configure"), context, options: Timeout(seconds));

static TargetBuildRef Build(WorkflowScope s, ContextRef context, string target, NodeRef after,
    double seconds = 7200) => s.Workflow.Build(s.Id("build"), context, target, [after], Timeout(seconds));

static NodeRef Invoke(WorkflowScope s, ContextRef context, string target, NodeRef after,
    double seconds = 7200) => s.Workflow.Invoke(s.Id("build"), context, target, [after], Timeout(seconds));

static NodeRef Test(WorkflowScope s, ContextRef context, NodeRef after, double seconds,
    string? label = null, string? regex = null, string? resource = null) =>
    s.Workflow.CTest(s.Id("test"), context, [after], n =>
    {
        n.TimeoutSeconds = seconds;
        n.LabelRegex = label;
        n.TestRegex = regex;
        if (resource is not null) n.Resources = [resource];
    });

static List<string> ApiArguments(string scenario = "chain") =>
    ["--benchmark", scenario, "--workers", "2", "--runs", "1", "--warmup", "0", "--payload-rounds", "1"];

static List<string> RuntimeArguments(string scenario = "deep_dag", bool fresh = true) =>
    ["--scenario", scenario, "--workers", "2", "--tasks", "65", "--iterations", "3",
        "--repeats", "2", "--warmup", "0", .. (fresh ? new[] { "--fresh-graph" } : Array.Empty<string>())];

static Action<WorkflowNode> Measurement(List<string> arguments) => n =>
{
    n.Arguments = arguments;
    n.Resources = ["benchmark-host"];
    n.TimeoutSeconds = 300;
};

static BenchmarkMetrics Metric(string path, string name) =>
    new("stdout", "json", [new(path, name, "us", "lower-is-better")]);

// Unit tests and sanitizers: same graph, distinct native build trees and policy.
static WorkflowManifest UnitTests(string name, string id, string? preset, string configuration,
    string buildDirectory, double timeout, Dictionary<string, string>? environment = null)
{
    var w = Workflow.Define(name, "..");
    var context = Native(w, id, preset, configuration, buildDirectory);
    NodeRef[] after = preset is null ? [] : [w.Configure("configure", context)];
    var build = w.Invoke("build-tests", context, "dagflow_tests", after);
    var test = w.CTest("unit-tests", context, [build], n =>
    {
        n.LabelRegex = "unit";
        n.Exclusive = true;
        n.TimeoutSeconds = timeout;
        if (environment is not null) n.Environment = environment;
    });
    return w.Compose([test]);
}

static WorkflowManifest Models()
{
    var w = Workflow.Define("validation-models", "..");
    var s = w.Scope("models");
    var c = Native(w, "models", "core");
    var build = Invoke(s, c, "dagflow_model_property_tests", Configure(s, c));
    var tests = new[] { ("property", "property|pbt"), ("fault-injection", "fault-injection") }
        .Select(x => w.CTest(s.Id(x.Item1), c, [build], n =>
        {
            n.LabelRegex = x.Item2;
            n.Resources = ["model-tests"];
            n.TimeoutSeconds = 3600;
        }));
    return w.Compose(tests);
}

static WorkflowManifest Adversarial()
{
    var w = Workflow.Define("validation-adversarial", "..");
    var c = Native(w, "tiny", "adversarial-tiny", "Debug");
    var configure = Configure(w.Scope("tiny"), c);
    var roots = new[] { ("schedule", "dagflow_schedule_exploration_tests", "schedule-exploration"),
                        ("adversarial", "dagflow_adversarial_tests", "adversarial") }
        .Select(x =>
        {
            var s = w.Scope(x.Item1);
            return Test(s, c, Invoke(s, c, x.Item2, configure), 3600, label: x.Item3, resource: "concurrency-tests");
        });
    return w.Compose(roots);
}

static WorkflowManifest Contention()
{
    var w = Workflow.Define("validation-contention", "..");
    var tiny = Native(w, "tiny", "adversarial-tiny", "Debug");
    var stress = Native(w, "stress", "runtime-check");
    var configure = w.Configure("configure", tiny, options: Timeout(1800));
    var stressConfigure = Configure(w.Scope("stress"), stress);
    var protocol = Test(w.Scope("protocol"), tiny,
        Invoke(w.Scope("protocol"), tiny, "dagflow_adversarial_tests", configure), 900,
        regex: "^dagflow_(scheduler_contention_protocol|scheduler_targeted_paths|deque_last_slot_race|parking_epoch_reuse)_test$",
        resource: "concurrency-tests");
    var pool = w.Build("pressure.pool", stress, "dagflow_pool_lifecycle_tests", [stressConfigure], Timeout(7200));
    var batch = w.Build("pressure.batch", stress, "dagflow_batch_submit_tests", [stressConfigure], Timeout(7200));
    var pressure = w.CTest("pressure.test", stress, [pool, batch], n =>
    {
        n.TestRegex = "^dagflow_(pool_lifecycle|batch_submit)_tests$";
        n.Resources = ["concurrency-tests"];
        n.TimeoutSeconds = 900;
    });
    var stressTest = Test(w.Scope("stress"), stress,
        Build(w.Scope("stress"), stress, "dagflow_stress_bench", stressConfigure), 180,
        regex: "^dagflow_main_harness_tests$");
    var runtime = Test(w.Scope("runtime"), stress,
        Build(w.Scope("runtime"), stress, "dagflow_runtime_suite", stressConfigure), 180,
        regex: "^dagflow_benchmark_suite_tests$");
    return w.Compose([protocol, pressure, stressTest, runtime]);
}

// Fuzzing: seed replay, campaigns and a shared configure prerequisite.
static WorkflowManifest FuzzSmoke()
{
    var w = Workflow.Define("validation-fuzz-smoke", "..");
    var c = Native(w, "fuzz", "fuzz", "Debug");
    var configure = w.Configure("configure", c);
    var build = w.Build("build-queues", c, "dagflow_fuzz_queues", [configure]);
    var seeds = w.CTest("queue-seeds", c, [build], n =>
    {
        n.TestRegex = "^dagflow_fuzz_queues$";
        n.Exclusive = true;
        n.TimeoutSeconds = 60;
    });
    return w.Compose([seeds]);
}

static WorkflowManifest FuzzCampaign()
{
    var w = Workflow.Define("validation-fuzz-campaign", "..");
    var c = Native(w, "fuzz", "fuzz", "Debug");
    var configure = w.Configure("configure", c);
    var campaign = w.Invoke("queues-campaign", c, "fuzz_dagflow_fuzz_queues", [configure], n =>
    {
        n.Exclusive = true;
        n.TimeoutSeconds = 180;
    });
    return w.Compose([campaign]);
}

static WorkflowManifest FuzzLayers()
{
    var w = Workflow.Define("validation-fuzz-layers", "..");
    var c = Native(w, "fuzz", "fuzz", "Debug", "../out/workflow-builds/fuzz-layers");
    var configure = w.Configure("configure", c, options: Timeout(1800));
    string[] layers = ["containers", "function", "scope", "pool", "graph", "parking", "lifecycle",
        "accounting", "scheduler", "credits", "allocation", "exceptions", "ranges", "graph_scope",
        "joins", "saturation", "scope_races", "wake_protocol"];
    var campaigns = from layer in layers
                    select w.Invoke($"{layer}-campaign", c, $"fuzz_dagflow_fuzz_{layer}", [configure], n =>
                    {
                        n.Exclusive = true;
                        n.TimeoutSeconds = 1800;
                    });
    return w.Compose(campaigns);
}

static WorkflowManifest FuzzEvidence()
{
    var w = Workflow.Define("validation-fuzz-evidence", "..");
    var c = Native(w, "fuzz", "fuzz", "Debug", "../out/workflow-builds/fuzz-evidence");
    var configure = w.Configure("configure", c, options: Timeout(1800));
    string[] layers = ["graph", "ranges", "wake_protocol"];
    var builds = layers.Select(layer => w.Build(layer.Replace('_', '-') + ".build", c,
        "dagflow_fuzz_" + layer, [configure], Timeout(7200))).ToArray();
    var seeds = w.CTest("seeds", c, builds, n =>
    {
        n.TestRegex = "^dagflow_fuzz_(graph|ranges|wake_protocol)$";
        n.TimeoutSeconds = 300;
    });
    return w.Compose([seeds]);
}

// Native packaging and cross-compilation: no attempt to run foreign binaries.
static WorkflowManifest BuildPackage()
{
    var w = Workflow.Define("validation-build-package", "..");
    var ci = Native(w, "ci", "ci-debug", "Debug");
    var dist = Native(w, "distribution", "distribution");
    var check = Configure(w.Scope("build-check"), ci);
    var prepare = w.Invoke("build-check.prepare", ci, "dagflow_tests", [check], Timeout(7200));
    var test = w.CTest("build-check.ctest", ci, [prepare], n => { n.LabelRegex = "build"; n.TimeoutSeconds = 1800; });
    var configure = Configure(w.Scope("package"), dist);
    var libraries = new[] { "static", "shared" }.Select(kind => w.Build("package." + kind, dist,
        "DagFlow_" + kind, [configure], Timeout(7200))).ToArray();
    var cpack = w.Invoke("package.cpack", dist, "package", libraries, Timeout(7200));
    return w.Compose([test, cpack]);
}

static WorkflowManifest CrossBuild()
{
    var w = Workflow.Define("validation-cross-build", "..");
    var targets = new[] { ("linux-arm64", "linux-arm64"), ("windows-x64", "windows-x64-from-linux"),
        ("android-arm64", "android-arm64"), ("wasm32", "wasm32-emscripten") };
    var roots = from target in targets
                let scope = w.Scope(target.Item1)
                let context = Native(w, target.Item1, target.Item2)
                let configure = Configure(scope, context)
                select Build(scope, context, "DagFlow_static", configure);
    return w.Compose(roots);
}

static WorkflowManifest Variants()
{
    var w = Workflow.Define("validation-variants", "..");
    var lto = from variant in new[] { ("thinlto", "bench-lto"), ("fulllto", "bench-full-lto") }
              let s = w.Scope(variant.Item1)
              let c = Native(w, variant.Item1, variant.Item2)
              let configure = w.Configure(s.Id("configure"), c)
              let build = w.Build(s.Id("build"), c, "dagflow_runtime_suite", [configure])
              select w.Run(s.Id("smoke"), build, options: Measurement(RuntimeArguments()));
    var allocators = from allocator in new[] { "mimalloc", "tbbmalloc" }
                     let s = w.Scope(allocator)
                     let c = Native(w, allocator, allocator)
                     let configure = w.Configure(s.Id("configure"), c)
                     let build = w.Invoke(s.Id("build"), c, "dagflow_tests", [configure])
                     select Test(s, c, build, 3600, label: "unit");
    return w.Compose(lto.Concat(allocators));
}

// PGO: a typed artifact dependency between independent native build trees.
static WorkflowManifest Pgo()
{
    var w = Workflow.Define("validation-pgo", "..");
    var variants = new[] { ("pgo", "generate", "use", "bench-pgo"),
        ("lto-pgo", "lto-generate", "lto-use", "bench-lto-pgo") };
    var roots = variants.Select(v =>
    {
        var scope = w.Scope(v.Item1);
        var generate = scope.Scope("generate");
        var use = scope.Scope("use");
        var producer = Native(w, v.Item2, v.Item4 + "-generate");
        var consumer = Native(w, v.Item3, v.Item4 + "-use");
        var configured = Configure(generate, producer);
        var merge = w.Invoke(generate.Id("merge"), producer, "dagflow_pgo_merge", [configured], n =>
        {
            n.Outputs = [new() { Name = "profile", Path = $"../out/pgo/{v.Item4}/dagflow.profdata" }];
            n.TimeoutSeconds = 10800;
        });
        var configure = w.Configure(use.Id("configure"), consumer, [merge], n =>
        {
            n.Inputs = [new() { From = merge.Id, Artifact = "profile" }];
            n.TimeoutSeconds = 1800;
        });
        var build = Build(use, consumer, "dagflow_runtime_suite", configure);
        return w.Run(use.Id("smoke"), build, options: Measurement(RuntimeArguments()));
    });
    return w.Compose(roots);
}

static WorkflowManifest Docs()
{
    var w = Workflow.Define("validation-docs-adopt", "..");
    var c = Native(w, "docs", null, buildDirectory: "../out/build/docs");
    return w.Compose([w.Invoke("docs.generate", c, "docs", options: Timeout(1800))]);
}

// Platform-wide engineering workflows. Each manifest keeps the upstream graph.
static WorkflowManifest Platform(bool windows)
{
    var w = Workflow.Define(windows ? "dagflow-windows" : "dagflow-linux", "..");
    var variants = windows
        ? new[] { ("ci", "ci-debug"), ("tiny", "adversarial-tiny") }
        : new[] { ("ci", "ci-debug"), ("asan", "check-asan"), ("tsan", "check-tsan"), ("tiny", "adversarial-tiny") };
    var roots = variants.Select(v =>
    {
        var s = w.Scope(v.Item1);
        var c = Native(w, v.Item1, v.Item2, "Debug");
        return Test(s, c, Invoke(s, c, "dagflow_tests", Configure(s, c)), 5400);
    }).ToList();
    if (windows)
    {
        var s = w.Scope("runtime");
        var c = Native(w, "runtime", "runtime-check");
        var prepare = Invoke(s, c, "dagflow_tests", Configure(s, c));
        roots.Add(Test(s, c, prepare, 5400, label: "benchmark|harness|schema"));
        var benchmarks = new (string Name, string Target, string[] Arguments)[]
        {
            ("suite", "dagflow_runtime_suite", ["--scenario", "idle_burst", "--workers", "4", "--tasks", "512",
                "--iterations", "64", "--repeats", "3", "--warmup", "1"]),
            ("stress", "dagflow_stress_bench", ["--workers", "4", "--tasks", "512", "--repeats", "3", "--warmup", "1",
                "--warmup-ms", "0", "--bursts", "2", "--idle-us", "100", "--verify", "exact"]),
            ("api", "dagflow_public_api_bench", ["--benchmark", "chain", "--workers", "4", "--runs", "5",
                "--warmup", "1", "--payload-rounds", "8"])
        };
        roots.AddRange(benchmarks.Select(b =>
        {
            var scope = s.Scope(b.Name);
            var build = Build(scope, c, b.Target, prepare, 3600);
            return w.Run(scope.Id("run"), build, options: n => { n.Arguments = [.. b.Arguments]; n.TimeoutSeconds = 1800; });
        }));
    }
    else
    {
        var fuzz = Native(w, "fuzz", "fuzz", "Debug");
        var s = w.Scope("fuzz");
        var build = Invoke(s, fuzz, "dagflow_fuzzers", Configure(s, fuzz));
        roots.Add(w.CTest(s.Id("smoke"), fuzz, [build], n => { n.LabelRegex = "fuzz"; n.TimeoutSeconds = 1800; }));
        var coverage = Native(w, "coverage", "coverage", "Debug");
        roots.Add(w.Invoke("coverage.report", coverage, "coverage-report", [Configure(w.Scope("coverage"), coverage)], Timeout(10800)));
    }
    var campaign = Native(w, "campaign", "runtime-campaign");
    roots.Add(w.Invoke("campaign.run", campaign, "run_dagflow_runtime_campaign", [Configure(w.Scope("campaign"), campaign)], n =>
    {
        n.TimeoutSeconds = 10800;
        n.Resources = ["bench-campaign"];
    }));
    return w.Compose(roots);
}

static WorkflowManifest Research()
{
    var w = Workflow.Define("dagflow-research-linux", "..");
    var c = Native(w, "research", null, buildDirectory: "../out/build/core");
    var queue = w.Invoke("research.queue-mutation", c, "dagflow_queue_mutation_campaign", options: n =>
    {
        n.Inputs = [new() { Path = "../include/dagflow/detail/ring_mpmc.hpp",
            Sha256 = "a00aa18a802fbed233ef3fad12c0b055a6bc99500ddb7d88100824cebcc529c7", Snapshot = true }];
        n.Outputs = [new() { Name = "queueReport", Path = "../out/queue-mutations/report.json" }];
        n.TimeoutSeconds = 10800;
        n.Resources = ["mutation"];
    });
    var protocol = w.Invoke("research.protocol-mutation", c, "dagflow_protocol_mutation_campaign", options: n =>
    {
        n.TimeoutSeconds = 10800;
        n.Resources = ["mutation"];
    });
    var weakMemory = w.Invoke("research.weak-memory", c, "dagflow_weak_memory_campaign", options: n =>
    {
        n.TimeoutSeconds = 10800;
        n.Resources = ["weak-memory"];
    });
    return w.Compose([queue, protocol, weakMemory]);
}

// Native profiling: backend selection is explicit; it is not guessed on the controller.
static WorkflowManifest Profile(bool windows)
{
    var w = Workflow.Define(windows ? "dagflow-profile-windows" : "dagflow-profile-linux", "..");
    var c = Native(w, "profile", windows ? "relwithdebinfo" : "bench-o3", windows ? "RelWithDebInfo" : "Release");
    var s = w.Scope("profile");
    var build = Build(s, c, "dagflow_runtime_suite", Configure(s, c));
    string[] modes = windows ? ["cpu", "scheduler"] : ["cpu", "scheduler", "counters"];
    var captures = modes.Select(mode => w.Profile(s.Id(mode), build, options: n =>
    {
        n.Arguments = ["--scenario", "idle_burst", "--workers", "4", "--tasks", "512", "--iterations", "64",
            "--repeats", "3", "--warmup", "1"];
        n.Options = new() { ["backend"] = windows ? "etw" : "perf", ["mode"] = mode, ["captureTimeoutSeconds"] = "300" };
        n.TimeoutSeconds = 600;
        n.Resources = ["profiler"];
    }));
    return w.Compose(captures);
}

static WorkflowManifest O3LtoProfile()
{
    var w = Workflow.Define("profile-main-o3-lto-linux", "..");
    var builds = new[] { ("o3", "bench-o3"), ("lto", "bench-o3-lto") }.Select(v =>
    {
        var s = w.Scope(v.Item1);
        var c = Native(w, v.Item1, v.Item2);
        return (Scope: s, Build: w.Build(s.Id("build"), c, "dagflow_stress_bench", [w.Configure(s.Id("configure"), c)]));
    }).ToArray();
    NodeRef previous = builds[1].Build;
    foreach (var b in builds)
    {
        previous = w.Run(b.Scope.Id("timing"), b.Build, [previous], n =>
        {
            n.Arguments = ["--workers", "1", "--scenario", "idle-burst"];
            n.Resources = ["measurement-host"];
            n.TimeoutSeconds = 300;
        });
    }
    foreach (var b in builds)
    {
        previous = w.Profile(b.Scope.Id("capture"), b.Build, [previous], n =>
        {
            n.Arguments = ["--workers", "1", "--scenario", "idle-burst"];
            n.Options = new() { ["backend"] = "perf", ["mode"] = "cpu", ["captureTimeoutSeconds"] = "300" };
            n.Constraints = new() { Profiler = new() { Backend = "perf", Mode = "cpu" } };
            n.Exclusive = true;
            n.TimeoutSeconds = 480;
        });
    }
    return w.Compose([previous]);
}

// Benchmark workflows: preserve process order and the actual History metric schema.
static WorkflowManifest BenchmarkSmoke()
{
    var w = Workflow.Define("benchmarks-smoke", "..");
    var c = Native(w, "bench", "runtime-campaign");
    var configure = w.Configure("configure", c);
    var api = w.Build("build-api", c, "dagflow_public_api_bench", [configure]);
    var chain = w.Run("api-chain", api, options: n => n.Arguments = ApiArguments());
    var parallel = w.Run("api-parallel-for", api, [chain], n => n.Arguments = ApiArguments("parallel-for"));
    var runtime = w.Build("build-runtime", c, "dagflow_runtime_suite", [parallel]);
    var dependency = w.Run("dependency-dag", runtime, options: n => n.Arguments = RuntimeArguments());
    var stealing = w.Run("steal-contention", runtime, [dependency], n => n.Arguments = RuntimeArguments("steal_heavy", fresh: false));
    var stress = w.Build("build-stress", c, "dagflow_stress_bench", [stealing]);
    var paced = w.Run("paced-ingress", stress, options: n => n.Arguments =
        ["--scenario", "external-contention", "--workers", "2", "--producers", "2", "--arrival-rate", "100000",
         "--tasks", "128", "--iterations", "16", "--repeats", "3", "--warmup", "0", "--warmup-ms", "0",
         "--json", "--latency", "--sample-stride", "1", "--verify", "exact"],
        metrics: Metric("scheduled_start_p99_us", "paced_scheduled_start_p99"));
    var idle = w.Run("idle-burst", stress, [paced], n => n.Arguments =
        ["--scenario", "idle-burst", "--workers", "2", "--tasks", "64", "--iterations", "0", "--bursts", "3",
         "--idle-us", "2000", "--submit-batch", "16", "--warmup", "0", "--warmup-ms", "0", "--json", "--verify", "exact"],
        metrics: Metric("start_p99_us", "burst_start_p99"));
    return w.Compose([idle]);
}

static WorkflowManifest BenchmarkCampaign()
{
    var w = Workflow.Define("benchmarks-campaign", "..");
    var c = Native(w, "bench", "runtime-campaign");
    var configure = w.Configure("configure", c);
    var api = w.Invoke("api-workloads", c, "run_dagflow_api_campaign", [configure], n =>
    { n.Exclusive = true; n.TimeoutSeconds = 3600; });
    var runtime = w.Invoke("scheduler-workloads", c, "run_dagflow_runtime_campaign", [api], n =>
    { n.Exclusive = true; n.TimeoutSeconds = 10800; });
    return w.Compose([runtime]);
}

static WorkflowManifest BenchmarkExtended()
{
    var w = Workflow.Define("benchmarks-extended", "..");
    var variants = new (string Id, string Preset, string Target, string Campaign, List<string> Arguments)[]
    {
        ("stress", "runtime-campaign", "dagflow_stress_bench", "run_dagflow_stress_campaign",
            ["--workers", "2", "--tasks", "128", "--warmup", "0", "--warmup-ms", "0", "--repeats", "1",
             "--bursts", "2", "--idle-us", "100", "--verify", "exact"]),
        ("tbb", "campaigns", "dagflow_tbb_bench", "run_dagflow_tbb_campaign", ApiArguments())
    };
    var roots = variants.SelectMany(v =>
    {
        var s = w.Scope(v.Id);
        var c = Native(w, v.Id, v.Preset);
        var configure = Configure(s, c);
        var build = Build(s, c, v.Target, configure);
        var smoke = w.Run(s.Id("smoke"), build, options: Measurement(v.Arguments));
        var campaign = w.Invoke(s.Id("campaign"), c, v.Campaign, [configure], n =>
        { n.TimeoutSeconds = 10800; n.Resources = ["benchmark-host"]; });
        return new[] { smoke, campaign };
    });
    return w.Compose(roots);
}

static WorkflowManifest GithubBenchmark()
{
    var w = Workflow.Define("benchmarks-github-adopt", "..");
    var c = Native(w, "github", null, buildDirectory: "../out/build/bench-github");
    var build = w.Build("github.build", c, "dagflow_github_suite", options: Timeout(7200));
    return w.Compose([w.Run("github.smoke", build, options: Measurement(RuntimeArguments("external_handles", fresh: false)))]);
}

static WorkflowManifest PreparePair()
{
    var w = Workflow.Define("benchmarks-prepare-pair", "..");
    var revisions = new[] { ("baseline", "../out/worktrees/baseline"), ("candidate", "..") };
    return w.Compose(from revision in revisions
                     let c = Native(w, revision.Item1, "bench-release", buildDirectory: "../out/workflow-builds/runtime-pair-" + revision.Item1,
                         sourceDirectory: revision.Item2)
                     select Configure(w.Scope(revision.Item1), c));
}

static WorkflowManifest HistoryBenchmark()
{
    var w = Workflow.Define("history-quick-benchmark", "..");
    var c = Native(w, "bench", null, buildDirectory: "../out/build/runtime-campaign");
    var build = w.Build("build-api", c, "dagflow_public_api_bench");
    // Do not substitute Benchmark(): the original has no trial metadata or exclusive flag.
    NodeRef? previous = null;
    for (int i = 0; i < 10; i++)
    {
        NodeRef[] after = previous is null ? [] : [previous];
        previous = w.Run("timing_main_" + i.ToString(CultureInfo.InvariantCulture), build, after,
            n => n.Arguments = ApiArguments());
    }
    return w.Compose([previous!]);
}

static WorkflowManifest RuntimeLoad()
{
    var w = Workflow.Define("validation-runtime-load", "..");
    var c = Native(w, "bench", "runtime-campaign");
    var configure = w.Configure("configure", c, options: Timeout(300));
    var runtime = w.Build("runtime.build", c, "dagflow_runtime_suite", [configure], Timeout(600));
    var stress = w.Build("stress.build", c, "dagflow_stress_bench", [configure], Timeout(600));
    var runtimeAll = w.Run("runtime.all", runtime, options: n =>
    {
        n.TimeoutSeconds = 120;
        n.Arguments = ["--scenario", "all", "--workers", "2", "--tasks", "1024", "--grain", "64",
            "--iterations", "16", "--warmup", "1", "--repeats", "2"];
    });
    var stressAll = w.Run("stress.all", stress, options: n =>
    {
        n.TimeoutSeconds = 120;
        n.Arguments = ["--scenario", "all", "--workers", "4", "--producers", "4", "--shards", "1", "--tasks", "2048",
            "--repeats", "2", "--bursts", "3", "--idle-us", "2000", "--warmup", "1", "--warmup-ms", "0", "--json", "--verify", "exact"];
    });
    var priority = w.Run("stress.paced-priority", stress, options: n =>
    {
        n.TimeoutSeconds = 120;
        n.Arguments = ["--scenario", "external-contention", "--workers", "4", "--producers", "4", "--shards", "1",
            "--arrival-rate", "250000", "--tasks", "1024", "--iterations", "16", "--repeats", "3", "--high-every", "8",
            "--priority-latency", "--sample-stride", "8", "--warmup", "1", "--warmup-ms", "0", "--json", "--verify", "exact"];
    }, metrics: new("stdout", "json", [
        new("priority_latency.high.start_p99_us", "priority_high_start_p99", "us", "lower-is-better"),
        new("priority_latency.normal.start_p99_us", "priority_normal_start_p99", "us", "lower-is-better")]));
    return w.Compose([runtimeAll, stressAll, priority]);
}

static WorkflowManifest RegressionEvidence()
{
    var w = Workflow.Define("runtime-regression-evidence", "..");
    var c = Native(w, "evidence", null, buildDirectory: "../out/workflow-builds/regression-evidence",
        sourceDirectory: "../out/worktrees/regression-evidence");
    var runtime = w.Invoke("runtime.campaign", c, "run_dagflow_runtime_campaign", options: n =>
    {
        n.Exclusive = true;
        n.TimeoutSeconds = 1200;
        n.Inputs = [new() { Path = "cases/regression-runtime.json", Snapshot = true }];
    });
    var stress = w.Invoke("stress.campaign", c, "run_dagflow_stress_campaign", [runtime], n =>
    {
        n.Exclusive = true;
        n.TimeoutSeconds = 1200;
        n.Inputs = [new() { Path = "cases/regression-stress.json", Snapshot = true }];
    });
    return w.Compose([stress]);
}
