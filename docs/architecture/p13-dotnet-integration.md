# P13 .NET and MSBuild integration

The implementation starts from `520d49d`, which provides the Node.js adapter and the shared durable process domain.

| Area | Integration contract | Qualified behavior |
| --- | --- | --- |
| Project model | Workspace-relative project identities, explicit global properties, and SDK-bound out-of-process MSBuild inspection | Static discovery, authorization, project references, and conditional and multi-target graph evaluation |
| Provisioning and restore | Shared verified component store, environment locks, explicit SDK binding, isolated package state, and NuGet evidence | Linux x64 managed SDK and ASP.NET Core runtime installation and offline lock verification |
| Execution | `DotNetExecutionSpec` in the process-domain DAG with shared supervision, artifact verification, and recovery | Typed admission, durable operation projection, and bounded failure with an invalid toolchain lock |
| Persistence and transport | Additive Cap’n Proto payload, typed RPC inspection, and shared execution and History services | Native input compatibility, RPC and SDK inspection and admission, reconnect, event replay, and artifact reads |
| Diagnostics | Shared test and coverage evidence, opt-in MSBuild binlogs, managed EventPipe, and operating-system process evidence | TRX, Cobertura, and OpenCover normalization and live binlog replay |
| Authoring and qualification | Typed C# workflow composition, fixtures, and self-hosting through the existing CLI | Typed composition and file-based export for the console and NativeAOT examples |

MSBuild owns project evaluation and internal build scheduling. The Host owns the outer DAG and admits project execution against the existing Workspace authority. A graph node is identified by its project file and evaluated global properties. The workflow step ID is a separate scheduling identity.

Execution uses an admitted toolchain lock and hashes declared inputs. A reusable result requires independently justified cache admission and verified outputs. Runtime behavior, dependency acquisition, and toolchain integrity have separate evidence.

## Platform qualification

Run on the target machine with the .NET 10 SDK and the platform's .NET NativeAOT compiler prerequisites. Run these commands from the repository root.

```text
dotnet build tests/CMakeWorkflow.IntegrationTests -c Release -warnaserror
dotnet msbuild eng/Architecture.proj -t:Validate
```

| Target | Publish |
| --- | --- |
| Linux x64 | `dotnet publish src/CMakeWorkflow -c Release -r linux-x64 -o out/dotnet-qualification -warnaserror` |
| Linux ARM64 | `dotnet publish src/CMakeWorkflow -c Release -r linux-arm64 -o out/dotnet-qualification -warnaserror` |
| Windows x64 | `dotnet publish src/CMakeWorkflow -c Release -r win-x64 -o out/dotnet-qualification -warnaserror` |
| Windows ARM64 | `dotnet publish src/CMakeWorkflow -c Release -r win-arm64 -o out/dotnet-qualification -warnaserror` |
| macOS x64 | `dotnet publish src/CMakeWorkflow -c Release -r osx-x64 -o out/dotnet-qualification -warnaserror` |
| macOS ARM64 | `dotnet publish src/CMakeWorkflow -c Release -r osx-arm64 -o out/dotnet-qualification -warnaserror` |

On Linux and macOS, run:

```text
dotnet tests/CMakeWorkflow.IntegrationTests/bin/Release/net10.0/CMakeWorkflow.IntegrationTests.dll out/dotnet-qualification/CMakeWorkflow --dotnet-live
```

On Windows, run:

```text
dotnet tests/CMakeWorkflow.IntegrationTests/bin/Release/net10.0/CMakeWorkflow.IntegrationTests.dll out/dotnet-qualification/CMakeWorkflow.exe --dotnet-live
```

The manually dispatched [.NET ecosystem live qualification workflow](../../.github/workflows/p13-dotnet-live.yml) uses this matrix. Archive checks validate Microsoft’s distribution digests and the expanded trees. Live execution evidence is currently recorded for Linux x64. The other targets require execution on the listed hosts.

## Recorded verification

| Check | Result |
| --- | --- |
| Strict Release | `dotnet build CMakeWorkflow.slnx -c Release --no-restore -warnaserror` passed with zero warnings and errors. |
| Architecture | Passed for 43 production projects and the policy fixtures, including MSBuild worker isolation. |
| Process schema generation | Cap’n Proto 1.2.0 generated the bindings and verified the generated source with `--check`. |
| Offline workflow contracts | Fluent builder and workflow contract tests passed. The managed Cap’n Proto suite passed canonical vectors, mapped input, and 10,000 seeded adversarial cases. |
| .NET project model | The integration test passed static discovery, evaluation authorization, and conditional and multi-target graph evaluation using the packaged worker. |
| Typed authoring | The C# builder test passed. The file-based example also exported standalone and NativeAOT manifests through the script response protocol. |
| Typed process persistence | The Release project build passed with zero warnings and errors. |
| Durable process RPC and Client SDK | The wire suite passed workspace-bound static inspection, authorization enforcement, typed .NET manifest preparation and admission, source deletion, replay, and artifact retrieval. |
| Node.js tooling regression | The Node.js project model, catalog, and managed provisioning foundation suite passed. |
| Node.js live workflow regression | The standalone workflow, external runner, Action Cache and fault evidence passed with both Linux x64 CLIs. |
| CMake workflow regression | The workflow integration suite passed with both Linux x64 CLIs. The durable RPC suite also passed. The crash test ran with a subreaper so the container could reap the deliberately orphaned child. |
| Managed distribution archives | Verified Microsoft’s SHA-512 and computed the store SHA-256 and tree digests. The SDK and .NET and ASP.NET Core runtime archives cover six platform pairs. Windows Desktop runtime archives cover Windows x64 and ARM64. The shared extractor verified both Windows SDK ZIPs with their explicit 1 GiB expansion limit. |
| Linux x64 managed installation | The .NET tooling tests installed SDK 10.0.405 and ASP.NET Core Runtime 10.0.16 in the shared store, replayed the environment lock after restore, and read the SDK's workload manifests and packs. The strict offline suite validated catalog selection, NuGet evidence, inventory and SDK metadata integrity. |
| Linux x64 console workflow | The managed CLI restored, built, ran and published the console application. Evaluated MSBuild inspection, NuGet provenance, artifact retrieval and workspace History passed. |
| Linux x64 workflow faults and NativeAOT fixture | A publish step that exited successfully failed verification when a required artifact was absent. The typed NativeAOT workflow published the standalone fixture and executed its verified binary by artifact reference. |
| Package Action Cache | The first pack produced the package, the second run restored its original artifact digest from the Action Cache, and source drift stopped execution before cache lookup. |
| Solution and target framework matrix | The typed workflow restored and built the two-project solution. The multi-target build verified separate `net8.0` and `net10.0` outputs. |
| ASP.NET Core and VSTest | The web workflow restored, built, tested, and published the fixture. The .NET test workflow preserved a normalized report when a test failed. The complete Linux x64 live suite passed with both the managed and NativeAOT CLIs. |
| Microsoft.Testing.Platform | The admitted .NET 10 SDK discovered a real MSTest test. The durable workflow ran it and published raw TRX and normalized results with verified digests. |
| MSBuild binlog replay | A Release worker replayed a real 360,803-byte binlog and returned 2,490 events, including 1 project, 130 target starts and 81 task starts. |
| Linux x64 NativeAOT bootstrap | The .NET 10 SDK and Clang 19 published and executed the standalone NativeAOT fixture. This check exercised the native compiler prerequisites directly. |
| Linux x64 NativeAOT CLI | The strict publish produced a stripped x86-64 ELF executable and included the framework-dependent MSBuild worker, its runtime configuration, and its contract assembly. |
| Linux x64 self-host workflow | All ten steps succeeded with the admitted SDK, including the strict Release build, architecture validation, four test steps, NativeAOT publication, and execution by verified artifact reference. The smoke step read NuGet evidence for 59 packages, and History recorded the successful operation. The resulting executable passed the complete .NET live suite and the CMake and Node.js workflow regressions. |
| MSBuild worker packaging | The worker builds as an AnyCPU, framework-dependent assembly. Strict project-model builds packaged its files for `linux-x64` and for `win-x64` with `Platform=x64`. A build with forced self-contained, AOT and trimming properties emitted a framework reference in the worker's runtime configuration. The Windows build was a packaging check on Linux. |
| Linux x64 EventPipe | The NativeAOT CLI orchestrated an `ExecuteAssembly` operation and published its 1,227,886-byte managed trace. Artifact download verified the digest and the file carried the `Nettrace` header. |
| Linux x64 cancellation evidence | A second embedded CLI canceled a running .NET application and repeated the request. The owning CLI finalized the operation as `canceled` and exited with code 130. The durable cancellation RPC suite also passed. |

Verification logs and archive evidence are retained in `out/p13-qualification`. The two Windows SDK extraction runs produced the same tree digests.

## Qualification boundaries

During ordinary restore the SDK creates a root `metadata` directory while probing its workload installation mode. Installed SDK tree verification accepts that directory when it is empty and confined to the verified root. Verification still rejects unexpected files and links. Archive extraction verification covers the original expanded tree. [SDK workload installation probe](https://github.com/dotnet/sdk/blob/v10.0.405/src/Cli/dotnet/Commands/Workload/Install/WorkloadInstallerFactory.cs#L84-L103)

The SDK inventory covers bundled workloads, manifests, workload sets, and packs. Installing additional workloads requires a verified catalog. NativeAOT prerequisites come from the target system toolchain. Process sampling and EventPipe provide separate evidence. Native sampling is unavailable through the typed .NET profiling option. Dedicated NuGet secret injection and automatic binlog redaction remain open. Binlog acquisition is opt-in.
