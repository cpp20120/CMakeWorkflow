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

Build the CLI before asking it to orchestrate its own workflow. Provision a separate workspace against the repository root and use its returned lock digest with the `selfhost` scenario:

```bash
dotnet build src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -warnaserror
mkdir -p "$PWD/out/dotnet-selfhost/bootstrap"
cp -R "$PWD/src/CMakeWorkflow/bin/Release/net10.0/." "$PWD/out/dotnet-selfhost/bootstrap/"
CLI=(dotnet "$PWD/out/dotnet-selfhost/bootstrap/CMakeWorkflow.dll")
SELFHOST_JSON=$("${CLI[@]}" workspace create cmwf-selfhost --tenant 00000000-0000-0000-0000-000000000201 --owner 00000000-0000-0000-0000-000000000202 --operation 00000000-0000-0000-0000-000000000203 --json)
SELFHOST_ID=$(jq -r '.workspace.id' <<<"$SELFHOST_JSON")
SELFHOST_PLAN=$("${CLI[@]}" tooling dotnet plan "$SELFHOST_ID" "$PWD" CMakeWorkflow.slnx --sdk-version 10.0.405 --json)
SELFHOST_SELECTION=$(jq -r '.selectionSha256' <<<"$SELFHOST_PLAN")
SELFHOST_SETUP=$("${CLI[@]}" tooling dotnet setup "$SELFHOST_ID" "$PWD" CMakeWorkflow.slnx --sdk-version 10.0.405 --yes --selection-sha "$SELFHOST_SELECTION" --json)
SELFHOST_LOCK=$(jq -r '.lockSha256' <<<"$SELFHOST_SETUP")
SELFHOST_DOTNET=$(jq -r '.dotNetExecutable' <<<"$SELFHOST_SETUP")
export DOTNET_ROOT="$(dirname "$SELFHOST_DOTNET")"
export PATH="$DOTNET_ROOT:$PATH"
mkdir -p "$PWD/.cmakeworkflow/dotnet-packages"
NUGET_PACKAGES="$PWD/.cmakeworkflow/dotnet-packages" "$SELFHOST_DOTNET" build CMakeWorkflow.slnx \
  -c Release -warnaserror --disable-build-servers -p:TreatWarningsAsErrors=true
SELFHOST_MANIFEST=$("${CLI[@]}" script compose examples/scripting/dotnet/workflow.cs --output-dir "$PWD/out/dotnet-selfhost" -- selfhost "$PWD" "$SELFHOST_LOCK" | sed -n 's/^SHA-256 [0-9a-f]*  //p')
"${CLI[@]}" workflow dotnet plan "$PWD" "$SELFHOST_MANIFEST"
"${CLI[@]}" workflow dotnet run "$PWD" "$SELFHOST_MANIFEST" "$PWD/out/dotnet-selfhost/results" selfhost-acceptance --jobs 2
"${CLI[@]}" history runs --db "$PWD/.cmakeworkflow/history.sqlite" --json
```

The bootstrap CLI runs from its own directory. The admitted SDK builds the test assemblies before composition so the workflow can bind their exact bytes. The workflow publishes the new CLI under the run directory and verifies its executable as an artifact. The smoke step runs that executable by artifact reference and reads the NuGet dependency evidence produced by restore. The History command above runs from the complete bootstrap deployment.
