# .NET workflows

CMakeWorkflow treats a .NET operation as a typed, SDK-bound workflow step. Use `CMakeWorkflow.Scripting` to declare restore, build, test, run, publish, package, or explicit MSBuild target operations. Composition produces a deterministic manifest and does not execute MSBuild or restore NuGet packages.

## Resolve and admit an SDK

Workspace discovery is static. Evaluated project inspection requires an admitted SDK and explicit authorization. Plan an SDK selection, review its identity, and provision it to the workspace toolchain lock:

```text
workflow dotnet inspect ROOT PROJECT --lock SHA --evaluate
tooling dotnet plan WORKSPACE_ID ROOT PROJECT --sdk-version 10.0.405
tooling dotnet setup WORKSPACE_ID ROOT PROJECT --sdk-version 10.0.405 --yes --selection-sha SELECTION_SHA
tooling dotnet verify WORKSPACE_ID --lock LOCK_SHA --offline
tooling dotnet verify WORKSPACE_ID --lock LOCK_SHA --offline --inventory --json
```

The lock hash binds workflow operations to the admitted SDK and runtime. Authorize evaluation only for trusted projects because MSBuild may load SDK resolvers and imports and execute property functions. The worker isolates MSBuild from the Host process. Evaluated code retains the worker account's filesystem and process access.

`--inventory` reports installed workload markers, workload manifest and set files with hashes, and installed packs from the verified SDK tree. Paths are relative to the SDK root. A bundled manifest can describe workloads that have no installation marker. Workload installation beyond the admitted distribution requires a verified workload catalog and is currently unavailable. Platform SDKs, system compilers, and packs restored through NuGet are outside this inventory's scope.

## Compose and execute

`Workflow.DotNet` accepts a `DotNetWorkflowStep` whose `DotNetExecutionSpec` names the project, lock, operation kind, configuration, target framework, runtime identifier, restore policy, publish options, test runner, artifacts, and profiling settings. Pass prerequisites as typed `DotNetOperationRef` values. `ComposeDotNet` closes dependencies and serializes the process-domain manifest.

```text
workflow dotnet plan ROOT MANIFEST
workflow dotnet run ROOT MANIFEST RESULTS REQUEST --jobs 4
workflow dotnet report ROOT OPERATION_ID
workflow dotnet artifacts ROOT OPERATION_ID
workflow dotnet artifacts ROOT OPERATION_ID ARTIFACT_ID DESTINATION
workflow dotnet cancel ROOT OPERATION_ID
```

Supply a unique request id for each run. After submission, the CLI writes the durable operation id to standard error. Use that id for report, artifact, and cancellation commands.

Use workspace-owned relative project and artifact paths. Declare output artifacts so the Host can verify and publish them. MSBuild schedules project references and executes their targets within a workflow operation. `Configuration`, `Platform`, TFM and RID are part of evaluated project identity where selected.

For NativeAOT, restore for the explicit host RID in a separate step, then publish with `NoRestore`. The Host verifies the installed compiler, linker and restored packs before launch and includes their identities in the operation artifact catalog. The typed `Platform` property selects an MSBuild platform independently of the Visual Studio developer environment used to locate native tools. Project and solution restores default both NuGet fallback settings to the Workspace package store only, rather than inheriting machine or SDK fallback caches. Explicit MSBuild fallback overrides remain possible, but NativeAOT admission and the Pack Action Cache reject inputs that name another package folder. NuGet may repeat the isolated store in generated imports; repeated references to that exact store are not an external input. NuGet’s `$(UserProfile)` spelling of the global package root is admitted only when the launch environment binds it to that exact Workspace store.

Offline restore restricts NuGet to explicit local package sources. Custom MSBuild tasks retain the worker account's network access. Use locked restore and checked-in NuGet lock files where the repository requires repeatable dependency resolution. Enable binlog retention explicitly because binlogs can contain environment values, imported project text, and credentials. Retained files may contain sensitive values verbatim.

`workflow dotnet dependencies ROOT ASSETS --lockfile LOCKFILE` reads resolved packages and the framework and RID targets recorded by NuGet. Omit `--lockfile` when the project has no lock file. `workflow dotnet binlog ROOT BINLOG --lock LOCK_SHA` replays an explicitly retained binlog with the SDK’s MSBuild reader.

The Action Cache accepts opted-in `Pack` steps with `NoBuild`, `NoRestore`, deterministic build properties, fingerprints for the package lock and restore assets, and one required package file in a run-local output directory. Set `CMAKEWORKFLOW_ARTIFACT_CAS` to an absolute store path and enable `CMAKEWORKFLOW_TRUST_DECLARED_DOTNET_CACHE=1` on a Host that trusts the declared input closure. Fingerprint imported build files and the compiled inputs consumed by packing.

Process resource measurements come from the shared supervisor. Use `ExecuteAssembly` with `EventPipe` and declare a run-local `.nettrace` artifact to acquire managed runtime evidence from the directly launched application. A CLI-hosted `Run` or `RunFile` can involve multiple processes that share diagnostic environment variables.

## Test evidence

`TestRunner = DotNetTestRunner.Auto` follows the .NET 10 SDK selection from the nearest `global.json` in the Workspace. An explicit `TestRunner` checks that selection. Set `test.runner` to `Microsoft.Testing.Platform` for a native MTP test project. The default SDK mode is VSTest. `ListTests` requests discovery in either mode, and `TestFilter` accepts VSTest filter syntax. Configure MTP selection with the test project's framework-specific options.

Declare a `Trx` report artifact to capture normalized results. VSTest uses its TRX logger. MTP test projects must register `Microsoft.Testing.Extensions.TrxReport` through their SDK profile or package references to produce TRX. For MTP builds that require an explicit MSBuild CPU limit, run a separate build step and set `NoBuild` on the test step. The legacy `TestingPlatformDotnetTestSupport` bridge and its forwarded arguments are outside this runner integration.

## Runnable examples and self-hosting

See [the runnable C# examples](../../../examples/scripting/dotnet/README.md) for console, solution, multi-target library, package, ASP.NET Core, NativeAOT, test matrix, and repository self-host workflows. The guide includes SDK provisioning, lock selection, workspace initialization, and CLI plan/run commands.

Self-hosting builds Release with warnings as errors, validates `eng/Architecture.proj`, executes the fingerprinted Release test assemblies, and publishes the NativeAOT CLI into a separate workflow output directory. Linux x64 live execution and the six-platform archive checks are recorded in the qualification report.

The P13 live workflow keeps warnings-as-errors enabled on macOS and qualifies the NativeAOT CLI with `StripSymbols=false`: [upstream Apple module-cache diagnostics](https://github.com/dotnet/runtime/pull/124266) are emitted by .NET 10 symbol splitting. This exercises the native executable, not separate dSYM packaging; the ordinary release workflow retains its existing symbol policy.
