# DagFlow: programmable engineering workflows

This example ports the 30 schema-v2 manifests in the real
[DagFlow](https://github.com/cpp20120/DagFlow) C++23 runtime project to the
CMakeWorkflow C# scripting API. The source is pinned to
[DagFlow `97f5b588`](https://github.com/cpp20120/DagFlow/tree/97f5b58836cea729fafbb7728564b6edb11f72b4/workflows).
The original manifests remain in DagFlow; this example and its authoring code
live in CMakeWorkflow. No changes to DagFlow are required.

The [script](workflow.cs) uses normal C# functions, scopes, LINQ, loops and
shared typed node references. It does not read or translate JSON while
composing a workflow. It reads original JSON only in the optional parity check.

## A real example: fuzz layer matrix

The `validation-fuzz-layers` workflow has one configure node and 18 exclusive
campaign nodes. Each campaign uses the same typed configure reference:

```csharp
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
```

Compare the [original manifest](https://github.com/cpp20120/DagFlow/blob/97f5b58836cea729fafbb7728564b6edb11f72b4/workflows/validation-fuzz-layers.json).
The same source includes a PGO pipeline with a verified producer artifact,
shared benchmark prerequisites, platform-specific profiler backends and
History metric extraction from native JSON stdout.

## Run the example

Use .NET 10 and a matching CMakeWorkflow executable and Scripting package.
From the CMakeWorkflow repository root, create a local feed using the version
in the script (or change the package directive to your installed version):

```sh
feed="$PWD/out/scripting-feed"
for package in Contracts Client Scripting; do
    dotnet pack "src/CMakeWorkflow.$package/CMakeWorkflow.$package.csproj" \
        -c Release -p:Version=0.1.0-script.1 -o "$feed"
done
export RestoreAdditionalProjectSources="$feed"

# Use a separate DagFlow checkout. This does not change tracked DagFlow files.
git clone https://github.com/cpp20120/DagFlow.git /tmp/dagflow-scripting
DAGFLOW=/tmp/dagflow-scripting
git -C "$DAGFLOW" checkout --detach 97f5b58836cea729fafbb7728564b6edb11f72b4
script="$PWD/examples/scripting/dagflow/workflow.cs"

# Enumerate the named workflows.
dotnet run --file "$script" -- --list

# Compare all 30 generated declarations against the pinned source manifests.
# No native compiler, configured build tree or Host is needed for this check.
dotnet run --file "$script" -- --verify "$DAGFLOW"

# Compose a single workflow using the standard script controller.
CMakeWorkflow script compose "$script" --output-dir "$DAGFLOW/workflows" -- validation-fuzz-layers

# Or export a manifest directly with the SDK; this prints the saved path.
manifest=$(dotnet run --file "$script" -- --save tests-managed "$DAGFLOW")
CMakeWorkflow workflow plan "$manifest"
CMakeWorkflow workflow run "$manifest" --results-dir "$DAGFLOW/out/workflow-runs/csharp-tests"
```

**Manifest base:** publish the generated manifest in `DagFlow/workflows`, not
in the CMakeWorkflow example directory. The source manifests use paths such
as `..`, `../out/build/core` and `cases/regression-runtime.json`, which are
relative to that directory. The generated content-addressed manifest is a new
file; it does not overwrite the original JSON. `--save` requires an existing
DagFlow `workflows` directory. The script can also be used with `script plan`
and `script run` by selecting an appropriate Host workspace and manifest base;
see the [scripting guide](../../../docs/en/workflows/scripting.md).

Actual execution requires the original DagFlow prerequisites (C++ toolchains,
CMake, Ninja, presets, optional dependencies, profiler permissions and
preconfigured adopted trees). The full campaigns can be expensive. Start with
`tests-managed` or `validation-fuzz-smoke`, and review the plan before dispatch.
For the exact prerequisites and known research-campaign limitations, see the
[pinned upstream workflow README](https://github.com/cpp20120/DagFlow/blob/97f5b58836cea729fafbb7728564b6edb11f72b4/workflows/README.md).

## Workflow catalog

Each name corresponds to `<name>.json` in the pinned DagFlow `workflows/`
directory. Choose it by passing the name after `--`.

| Area | Workflows |
| --- | --- |
| Unit tests and sanitizers | `tests-managed`, `tests-adopt`, `validation-asan`, `validation-tsan` |
| Models and concurrency | `validation-models`, `validation-adversarial`, `validation-contention` |
| Fuzzing | `validation-fuzz-smoke`, `validation-fuzz-campaign`, `validation-fuzz-layers`, `validation-fuzz-evidence` |
| Build variants and packaging | `validation-build-package`, `validation-cross-build`, `validation-variants`, `validation-pgo`, `validation-docs-adopt` |
| Platform workflows | `dagflow-linux`, `dagflow-windows`, `dagflow-research-linux` |
| Profiling | `dagflow-profile-linux`, `dagflow-profile-windows`, `profile-main-o3-lto-linux` |
| Benchmarks and History | `benchmarks-smoke`, `benchmarks-campaign`, `benchmarks-extended`, `benchmarks-github-adopt`, `benchmarks-prepare-pair`, `history-quick-benchmark`, `validation-runtime-load`, `runtime-regression-evidence` |

## Parity contract

`--verify` deserializes the pinned source and generated manifest using the
existing `WorkflowDefinitionJson` contract and compares the complete DTO
content, ignoring only node declaration order and equivalent dependency
representations. In particular, a producer reference in `inputs[].from` adds a
DAG edge in the original JSON; the C# authoring API also requires its typed
node reference in `after`. The checker normalizes both forms to the same edge.
It checks that authoring each workflow twice produces identical SHA-256 values.
The output need not be byte-for-byte identical to handwritten JSON.

This is an authoring example, not a new execution engine, a replacement for
DagFlow's existing CMake targets, or a full native execution acceptance test.
Schema-v1 generator recipes under `workflows/recipes/` and benchmark case
input files under `workflows/cases/` are not ported: these are different
contracts, not schema-v2 workflow manifests. The case inputs are still used by
`runtime-regression-evidence` without copying or changing them.
