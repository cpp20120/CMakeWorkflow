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

The lock hash binds workflow operations to the admitted SDK/runtime selection. Select the workspace and project paths from the intended repository. Do not treat evaluation as safe for untrusted projects: MSBuild evaluation may load SDK resolvers and imports and execute property functions. The worker process limits impact but is not a complete security sandbox.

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

The run request id is caller supplied and must be unique. The CLI writes the durable operation id to standard error after submission; use that returned id for report, artifact, and cancellation commands.

Use workspace-owned relative project and artifact paths. Declare output artifacts explicitly so the Host can verify and publish them. MSBuild owns project-reference scheduling and target execution; a project reference is not automatically an independent CMakeWorkflow node. `Configuration`, `Platform`, TFM and RID are part of evaluated project identity where selected.

Restore is network-sensitive unless package sources and offline policy say otherwise. Use locked restore and checked-in NuGet lock files where the repository requires repeatable dependency resolution. Binlogs may contain environment values, imported project text, and credentials; retention is explicit and collection is not a claim of automatic redaction.

`workflow dotnet dependencies ROOT ASSETS --lockfile LOCKFILE` reads resolved packages and the framework and RID targets recorded by NuGet. Omit `--lockfile` when the project has no lock file. `workflow dotnet binlog ROOT BINLOG --lock LOCK_SHA` replays an explicitly retained binlog with the SDK’s MSBuild reader.

The Action Cache accepts opted-in `Pack` steps with `NoBuild`, `NoRestore`, deterministic build properties, fingerprints for the package lock and restore assets, and one required package file in a run-local output directory. Set `CMAKEWORKFLOW_ARTIFACT_CAS` to an absolute store path and enable `CMAKEWORKFLOW_TRUST_DECLARED_DOTNET_CACHE=1` on a Host that trusts the declared input closure. Fingerprint imported build files and the compiled inputs consumed by packing.

Process resource measurements come from the shared supervisor. Use `ExecuteAssembly` with `EventPipe` and declare a run-local `.nettrace` artifact to acquire managed runtime evidence from the directly launched application. A CLI-hosted `Run` or `RunFile` can involve multiple processes that share diagnostic environment variables.

## Test evidence

`TestRunner = DotNetTestRunner.Auto` follows the .NET 10 SDK selection from the nearest `global.json` in the Workspace. An explicit `TestRunner` checks that selection. Set `test.runner` to `Microsoft.Testing.Platform` for a native MTP test project. The default SDK mode is VSTest. `ListTests` requests discovery in either mode, and `TestFilter` accepts VSTest filter syntax. Configure MTP selection with the test project's framework-specific options.

Declare a `Trx` report artifact to capture normalized results. VSTest uses its TRX logger. MTP test projects must register `Microsoft.Testing.Extensions.TrxReport` through their SDK profile or package references to produce TRX. For MTP builds that require an explicit MSBuild CPU limit, run a separate build step and set `NoBuild` on the test step. The legacy `TestingPlatformDotnetTestSupport` bridge and its forwarded arguments are outside this runner integration.

## Runnable examples and self-hosting

See [the runnable C# examples](../../../examples/scripting/dotnet/README.md) for console, solution, multi-target library, package, ASP.NET Core, NativeAOT, test matrix, and repository self-host workflows. The guide includes SDK provisioning, lock selection, workspace initialization, and CLI plan/run commands.

Self-hosting builds Release with warnings as errors, validates `eng/Architecture.proj`, executes already-built test assemblies, and publishes the NativeAOT CLI into a separate workflow output directory. It does not replace the active orchestration executable. Run the tests and architecture check using the repository's .NET infrastructure before starting the workflow. Live execution qualification is currently limited to the host platform; cross-platform archive inspection does not establish live qualification.
