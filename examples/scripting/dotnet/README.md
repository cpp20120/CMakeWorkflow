# .NET workflow examples

`workflow.cs` is a C# file-based app that uses `CMakeWorkflow.Scripting` to compose a typed process-domain manifest. The CLI executes the declared operations after submission.

## Console fixture

Run from the repository root with .NET 10, `jq`, and network access to the official .NET distribution and NuGet feeds. Keep the tool store, workspace catalog, and artifact CAS outside the source tree:

```bash
set -euo pipefail
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
EXAMPLE_DATA=$(mktemp -d "${TMPDIR:-/tmp}/cmworkflow-dotnet.XXXXXXXX")
export CMAKEWORKFLOW_TOOL_STORE="${CMAKEWORKFLOW_TOOL_STORE:-$EXAMPLE_DATA/tool-store}"
export CMAKEWORKFLOW_WORKSPACE_CATALOG="${CMAKEWORKFLOW_WORKSPACE_CATALOG:-$EXAMPLE_DATA/workspaces}"
export CMAKEWORKFLOW_ARTIFACT_CAS="${CMAKEWORKFLOW_ARTIFACT_CAS:-$EXAMPLE_DATA/cas}"
mkdir -p "$CMAKEWORKFLOW_TOOL_STORE" "$CMAKEWORKFLOW_WORKSPACE_CATALOG" "$CMAKEWORKFLOW_ARTIFACT_CAS"
dotnet build src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -warnaserror
CLI=(dotnet "$PWD/src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll")
FIXTURE_ROOT="$EXAMPLE_DATA/fixtures"
cp -R "$PWD/tests/fixtures/dotnet" "$FIXTURE_ROOT"
WORKSPACE_JSON=$("${CLI[@]}" workspace create dotnet-console --tenant 00000000-0000-0000-0000-000000000101 --owner 00000000-0000-0000-0000-000000000102 --operation 00000000-0000-0000-0000-000000000103 --json)
WORKSPACE_ID=$(jq -r '.workspace.id' <<<"$WORKSPACE_JSON")
PLAN=$("${CLI[@]}" tooling dotnet plan "$WORKSPACE_ID" "$FIXTURE_ROOT" console/Hello.csproj --sdk-version 10.0.405 --json)
SELECTION=$(jq -r '.selectionSha256' <<<"$PLAN")
SETUP=$("${CLI[@]}" tooling dotnet setup "$WORKSPACE_ID" "$FIXTURE_ROOT" console/Hello.csproj --sdk-version 10.0.405 --yes --selection-sha "$SELECTION" --json)
DOTNET_LOCK=$(jq -r '.lockSha256' <<<"$SETUP")
"${CLI[@]}" tooling dotnet verify "$WORKSPACE_ID" --lock "$DOTNET_LOCK" --offline --json
MANIFEST=$("${CLI[@]}" script compose examples/scripting/dotnet/workflow.cs --output-dir "$FIXTURE_ROOT" -- console "$FIXTURE_ROOT" "$DOTNET_LOCK" | sed -n 's/^SHA-256 [0-9a-f]*  //p')
"${CLI[@]}" workflow dotnet plan "$FIXTURE_ROOT" "$MANIFEST"
"${CLI[@]}" workflow dotnet run "$FIXTURE_ROOT" "$MANIFEST" "$FIXTURE_ROOT/results" console-acceptance --jobs 2
```

The run command writes the durable operation id to standard error. Use it with `workflow dotnet report "$FIXTURE_ROOT" OPERATION_ID` and `workflow dotnet artifacts "$FIXTURE_ROOT" OPERATION_ID`. Retrieve a verified artifact with `workflow dotnet artifacts "$FIXTURE_ROOT" OPERATION_ID ARTIFACT_ID DESTINATION`.

## Scenarios

Change the `console` script argument in the `script compose` command to one of these scenarios and keep the fixture root as the Workspace.

| Scenario | Fixture | Coverage |
| --- | --- | --- |
| `console` | `console/Hello.csproj` | Restore, build, run, publish |
| `solution` | `solution/CMakeWorkflow.Fixture.slnx` | Solution build and project reference |
| `multitarget` | `multitarget/Library.csproj` | `net8.0` and `net10.0` build matrix |
| `package` | `package/Package.csproj` | NuGet package creation |
| `web` | `web/Web.csproj` | Restore, build, test and publish |
| `aot` | `aot/Aot.csproj` | NativeAOT publish and native execution on the current RID |
| `tests` | `tests/Tests.csproj` | Test framework and TFM matrix |
| `selfhost` | repository root | Strict Release build, architecture validation, test assemblies, NativeAOT output |

For `multitarget`, pass `net8.0 net10.0` after the lock. For `aot`, pass a RID such as `linux-x64`. Other RIDs require their matching host and toolchain.

## Self-hosting

Use a complete bootstrap CLI deployment and a separate clean checkout. Compose from the bootstrap checkout so compiling the C# authoring script does not create build outputs in the target checkout.

```bash
BOOTSTRAP_ROOT=$PWD
TARGET=$(mktemp -d "${TMPDIR:-/tmp}/cmworkflow-selfhost.XXXXXXXX")
git worktree add --detach "$TARGET" HEAD
CLI=(/absolute/path/to/bootstrap/CMakeWorkflow)
SELFHOST_JSON=$("${CLI[@]}" workspace create cmwf-selfhost --tenant 00000000-0000-0000-0000-000000000201 --owner 00000000-0000-0000-0000-000000000202 --operation 00000000-0000-0000-0000-000000000203 --json)
SELFHOST_ID=$(jq -r '.workspace.id' <<<"$SELFHOST_JSON")
SELFHOST_PLAN=$("${CLI[@]}" tooling dotnet plan "$SELFHOST_ID" "$TARGET" CMakeWorkflow.slnx --sdk-version 10.0.405 --json)
SELFHOST_SELECTION=$(jq -r '.selectionSha256' <<<"$SELFHOST_PLAN")
SELFHOST_SETUP=$("${CLI[@]}" tooling dotnet setup "$SELFHOST_ID" "$TARGET" CMakeWorkflow.slnx --sdk-version 10.0.405 --yes --selection-sha "$SELFHOST_SELECTION" --json)
SELFHOST_LOCK=$(jq -r '.lockSha256' <<<"$SELFHOST_SETUP")
SELFHOST_DOTNET=$(jq -r '.dotNetExecutable' <<<"$SELFHOST_SETUP")
export DOTNET_ROOT="$(dirname "$SELFHOST_DOTNET")"
export PATH="$DOTNET_ROOT:$PATH"
mkdir -p "$TARGET/.cmakeworkflow/selfhost"
SELFHOST_MANIFEST=$("${CLI[@]}" script compose "$BOOTSTRAP_ROOT/examples/scripting/dotnet/workflow.cs" --output-dir "$TARGET/.cmakeworkflow/selfhost" -- selfhost "$TARGET" "$SELFHOST_LOCK" | sed -n 's/^SHA-256 [0-9a-f]*  //p')
"${CLI[@]}" workflow dotnet plan "$TARGET" "$SELFHOST_MANIFEST"
"${CLI[@]}" workflow dotnet run "$TARGET" "$SELFHOST_MANIFEST" "$TARGET/.cmakeworkflow/selfhost/results" selfhost-acceptance --jobs 2
"${CLI[@]}" history runs --db "$TARGET/.cmakeworkflow/history.sqlite" --json
```

The workflow fingerprints the target sources at composition and verifies them at dispatch. Its Release build produces the managed test assemblies. Each test consumes a verified producer bundle containing its assembly, runtime configuration, dependency manifest, and runtime dependencies. The NativeAOT publish writes to a separate run directory. The smoke step executes the verified native binary and reads NuGet dependency evidence from the target checkout.
