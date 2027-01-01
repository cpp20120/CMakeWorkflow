# External .NET API

## SDK boundary

The current SDK distribution and external-consumer validation cover the following assemblies:

| Assembly | External role |
| --- | --- |
| `CMakeWorkflow.Client` | Client connection, local/SSH transport options, service facades, durable operation handles, SDK request/result models and errors. |
| `CMakeWorkflow.Contracts` | Shared workflow and recipe DTOs, workflow authoring builders and node references. |
| `CMakeWorkflow.Scripting` | [LINQ composition and manifest materialization](../en/workflows/scripting.md) over Contracts and Client. |

This boundary is evidenced by the [package and package-only NativeAOT consumer steps](../../.github/workflows/ci.yml),
[distribution packaging](../../tools/scripts/ci-package-artifacts.ps1) and
[package dependency audit](../../tests/CMakeWorkflow.Client.AotSmoke/PackageAudit.cs). The Client project references Contracts,
StreamJsonRpc and SSH.NET; external consumers do not need references to Host, Core, CMake, History, Tooling, Profiling
or Campaigns.

This identifies the intended external .NET integration boundary. A formal source/binary compatibility policy and a
committed API compatibility baseline are not currently present in the repository. CI validates package contents and
consumer scenarios, but does not run an API compatibility diff against a previous package. Tagged release version
validation alone does not establish that compatibility.

## Developer Lifecycle API

`CMakeWorkflow.Developer` is a public project-reference API for lifecycle preparation and dispatch. It exposes SDK and configuration planning, lock approvals, project scaffolding, durable workflow publication and execution through `CMakeWorkflow.Client`. The independent `CMakeWorkflow.Developer.AotSmoke` consumer validates this boundary without the CLI project. The current Client and Contracts package distribution is unchanged. See the [Developer Lifecycle reference](../en/workflows/developer-lifecycle.md).

`WorkflowScriptCompiler.ComposeAsync` in Developer launches the installed .NET SDK and verifies the invocation response. Callers own their output streams. See [script authoring](../en/workflows/scripting.md#script-cli).

Engineering Kit contracts are in `CMakeWorkflow.Contracts.Kits`. Catalog, selection and approval operations and the Kit-aware lifecycle entry points are in `CMakeWorkflow.Developer`. See the [Engineering Kits reference](../en/toolchains/engineering-kits.md).

## Implementation assemblies and other external contracts

| Assembly | Responsibility; external integration path |
| --- | --- |
| `CMakeWorkflow.Core` | Process execution and internal operation/backend contracts; consumed by in-repository adapters. |
| `CMakeWorkflow.CMake` | Planning, runner, File API, provenance, recovery and recipe implementation; use SDK workflow/recipe services or CLI. |
| `CMakeWorkflow.Host` | Server sessions, RPC dispatch, acceptance, authorization and persistence; connect through SDK or documented JSON-RPC. |
| `CMakeWorkflow.Profiling` | Capture, analysis, historical schedules and profiling adapter; use SDK profiling services or CLI. |
| `CMakeWorkflow.History` | SQLite indexing, querying and statistical implementation; use SDK History services or CLI. |
| `CMakeWorkflow.Tooling` | Tool discovery, environment probing and installers; use SDK tooling/provisioning services or CLI. |
| `CMakeWorkflow.Campaigns` | Campaign implementations; use SDK campaign services or CLI. |
| `CMakeWorkflow` | Executable and CLI dispatch; invoke its documented commands as a process. |

These eight assemblies are not part of the audited external .NET SDK package boundary. Their `public` declarations
allow cross-assembly composition inside the repository; the modifier alone does not establish an embedding or plugin
contract. Their publicly accessible source types are listed separately in
[Implementation assembly API inventory](implementation-api.md).

CLI commands and the negotiated Host JSON-RPC wire protocol are external integration surfaces in their own right.
Their documented commands, method names, JSON fields, capability checks and schema versions have their own contracts.
This does not make Host CLR DTOs, `HostJson`, `DoctorSession`, ledger tables or direct SQLite access into the client SDK.
Likewise, the public `IWorkflowOperationExecutor` in Core is an internal cross-assembly extension boundary used by the
profiling adapter; it is not a third-party plugin loading API. See [architecture](../en/reference/architecture.md),
[CLI reference](../en/reference/cli.md), [Host IPC](../en/host/host-ipc.md) and [Host read API](../en/host/host-read-api.md).

## Node.js inspection and provisioning

The versioned Node.js CLI covers Workspace discovery, typed package inspection and managed toolchain planning,
installation and verification. Use the [Node.js CLI reference](../en/toolchains/nodejs.md). The CLR provider interfaces
and implementation records are listed in the [ecosystem provider API inventory](implementation-api.md#ecosystem-provider-apis).

## .NET and MSBuild workflows

| API | Contract |
| --- | --- |
| `ExecutionService.InspectDotNetProjectsAsync(DotNetProjectQuery, CancellationToken)` | Queries static project inventory or requests explicitly authorized MSBuild evaluation using an admitted SDK lock. The `dotnet/inspect` capability returns structured diagnostics and omits captured child console streams. |
| `ExecutionService.StartAsync(ExecutionStartOptions, CancellationToken)` | Submits a prepared .NET manifest in the existing `process` domain. The operation handle exposes status, cancellation, recovery, events and artifact reads. |
| `DotNetProjectQuery`, `DotNetProjectInspection`, `DotNetProjectSummary`, `DotNetSolutionProject` | Select a project and evaluation dimensions, and describe evaluated properties, items and diagnostics. Solution project mappings identify configurations excluded from the build. |
| `DotNetWorkflowDefinition`, `DotNetWorkflowStep`, `DotNetExecutionSpec` | Author schema-1 process workflows with SDK locks, .NET operations, input fingerprints, declared outputs and scheduling constraints. |
| `DotNetNuGetCredentialReference` | Names a NuGet package source and a Host-owned credential binding for restore. `DotNetExecutionSpec.RestoreCredentials` carries references without credential values. |
| `DotNetBinlogRetention` | `DotNetExecutionSpec.BinlogRetention` controls the retention of an opted-in MSBuild binlog. Local raw retention and publication each require an explicit policy. |
| `DotNetProjectPropertiesJsonConverter` | Supplies deterministic property-map serialization for CLR consumers and source-generated JSON contexts in the CLI and Client. |
| `DotNetWorkflowJson` | Source-generated serialization metadata for the typed .NET workflow. |
| `DotNetBinlogInspection`, `DotNetBinlogEvent` | Describe the structured event stream emitted by the isolated MSBuild binary log reader. |

See the [.NET workflow guide](../en/toolchains/dotnet-workflows.md) and [implementation API inventory](implementation-api.md#ecosystem-provider-apis).

## Internal wire DTOs

`OperationArtifactListRequest` and `OperationArtifactChunkRequest` in Client are internal wire shapes used by
`IClientRpc`, source-generated JSON metadata and operation-handle implementations. External callers use
`WorkflowOperation.ListArtifactsAsync`, `ReadArtifactChunkAsync` and `DownloadArtifactAsync` with the public artifact
models. Those public result/catalog models remain in the SDK export inventory. The corresponding Host wire shapes and
JSON fields are unchanged. See [artifact contracts](../../src/CMakeWorkflow.Client/Workflows/OperationArtifactContracts.cs)
and [operation handle](../../src/CMakeWorkflow.Client/Workflows/WorkflowOperation.cs).

Public errors and returned data models remain relevant to consumers even when their namespace is `Protocol` or their
implementation uses serialization. Namespace names alone do not determine support status.

## Explicit recovery revision

`WorkflowOperation.ExecuteResumeAsync(long revision, CancellationToken ct = default)` requires an explicit revision.
In the current protocol, reconciliation records revision 1 and resume admission records revision 2. The value 2 is a
persisted protocol transition, not an operation-independent retry count or evidence that an operation is admitted.
Pass the `RecoverySnapshot.Revision` returned by this operation's successful `AdmitResumeAsync`, or obtained by
`InspectRecoveryAsync` after that admission. The SDK neither fetches nor substitutes a revision for the caller.
The Host still verifies admission, quiescence, cancellation and checkpoint/attempt evidence before execution.

An RPC cancellation or lost reply does not undo committed scheduling or stop the Host-owned recovery attempt.
Inspect the original operation after an uncertain response; do not infer that it is safe to redispatch. Recovery revision
is distinct from the cancellation-intent revision. See [process recovery](../en/workflows/process-execution.md#explicit-recovery-and-resume).

Code that previously constructed the two Client wire requests must use the public operation-handle methods instead.
Calls to `ExecuteResumeAsync()` must now supply the observed admission revision; the previous default argument is removed.

## Programmable engineering and History

| API | Role |
| --- | --- |
| `Developer.EngineeringProject` | Discovers SDK projects and exposes Kit, profile and inspection APIs. |
| `Developer.ReviewedEngineeringWorkflow` | Rechecks reviewed evidence, materializes a Scripting manifest, delivers exact reviewed bytes and performs Host preflight. |
| `HistoryService.WaitForIndexAsync`, `GetOperationRunsAsync`, `QueryOperationAsync` | Observe indexing, retrieve committed run identities and query measurements by operation. |
| `HistoryService.EnumerateRunPagesAsync` | Read a bounded number of typed History pages with an opaque cursor. |
| `WorkflowOperation.WaitForHistoryAsync`, `GetMeasurementsAsync` | Read History for an existing durable operation handle. |
| `HistoryComparisonSelection` | Match explicit series and expected build environments in `HistoryCompareQuery`. |
| `PerformanceAnalysis.Summarize`, `HistorySampleSummary` | Group measurements and calculate shared descriptive statistics. |
| `RegressionPolicy`, `RegressionDecision`, `RegressionGate` | Evaluate and aggregate deterministic CI decisions from existing History evidence. |

See the [engineering and analysis guide](../en/history/programmable-engineering.md).

## Local Clang tools

`Developer.ClangTools.RunAsync(ClangToolRequest, Action<ClangToolDiagnostic>?, CancellationToken)` runs local source formatting and compilation-database checks. The diagnostic callback can be called concurrently. Input selection and execution options are documented in the [Clang tools reference](../en/toolchains/clang-tools.md).

## Reading the signatures

Signatures retain parameter defaults, nullable annotations, generic constraints and base types. Referenced types are
namespace-qualified. Public and externally accessible protected members are included; internal/private types, test
projects, inherited members, implicit default constructors, record-synthesized equality/deconstruction members and
source-generator output are omitted. Primary constructors are shown on type declarations. Positional record properties
are represented by their constructor parameters. Attributes, method bodies and non-constant initializers remain in the
linked source.

Type descriptions come from the existing XML documentation. Member-level contracts, including cancellation,
acceptance, ownership and recovery, remain in the linked source. Type and member identities were verified against the
Release assembly metadata.

## SDK export inventory

| Assembly | Publicly accessible source types | Member entries |
| --- | ---: | ---: |
| [CMakeWorkflow.Client](#cmakeworkflowclient) | 113 | 126 |
| [CMakeWorkflow.Contracts](#cmakeworkflowcontracts) | 29 | 96 |
| [CMakeWorkflow.Scripting](#cmakeworkflowscripting) | 8 | 29 |
| **Total** | **150** | **251** |

## CMakeWorkflow.Scripting

| Public type | Source | Members |
| --- | --- | --- |
| `Workflow` | [Workflow.cs](../../src/CMakeWorkflow.Scripting/Workflow.cs) | `Name`, `Define`, `Scope`, `Context`, `Inspect`, `Configure`, `Build`, `Invoke`, `CTest`, `Run`, `Profile`, `ProfileSnapshot`, `Compose` |
| `ContextRef`, `NodeRef`, `TargetBuildRef` | [WorkflowReferences.cs](../../src/CMakeWorkflow.Scripting/WorkflowReferences.cs) | `Id` on context and node references; `TargetBuildRef` inherits from `NodeRef` |
| `WorkflowManifest` | [WorkflowManifest.cs](../../src/CMakeWorkflow.Scripting/WorkflowManifest.cs) | `Name`, `Sha256`, `FileName`, `CopyBytes`, `ToDefinition`, `SaveAsync`, `PrepareAsync`, `AtHost` |
| `WorkflowScript` | [WorkflowScript.cs](../../src/CMakeWorkflow.Scripting/WorkflowScript.cs) | `ExportAsync` |
| `WorkflowScope` | [WorkflowScope.cs](../../src/CMakeWorkflow.Scripting/WorkflowScope.cs) | `Workflow`, `InstanceId`, `Id`, `Scope` |
| `WorkflowBenchmarks` | [WorkflowBenchmarks.cs](../../src/CMakeWorkflow.Scripting/WorkflowBenchmarks.cs) | `Benchmark` |

The [Scripting guide](../en/workflows/scripting.md) documents deterministic ordering and the boundary between preparation and
durable Host submission.

## CMakeWorkflow.Client

### Namespace `CMakeWorkflow.Client`

#### `CMakeWorkflowClient`

Owns one initialized RPC connection and its service facades.

Service facades and operation handles borrow this client and become unusable after disposal. Request cancellation is
cooperative RPC cancellation, not a durable request to stop accepted execution. An interrupted mutation may already have
committed; the SDK does not reconnect or retry it automatically. For uncertain starts, reconnect to the same Host
workspace and find the saved ClientRequestId before deciding what to do. Connected persistent Hosts outlive this client.
Launched private Hosts are owned by the client and stop with its lifetime.

Source: [src/CMakeWorkflow.Client/CMakeWorkflowClient.cs](../../src/CMakeWorkflow.Client/CMakeWorkflowClient.cs#L27), [src/CMakeWorkflow.Client/Transport/CMakeWorkflowClient.Ssh.cs](../../src/CMakeWorkflow.Client/Transport/CMakeWorkflowClient.Ssh.cs#L8), [src/CMakeWorkflow.Client/Transport/CMakeWorkflowClient.SshNet.cs](../../src/CMakeWorkflow.Client/Transport/CMakeWorkflowClient.SshNet.cs#L6), [src/CMakeWorkflow.Client/Transport/CMakeWorkflowClient.SshNetLaunch.cs](../../src/CMakeWorkflow.Client/Transport/CMakeWorkflowClient.SshNetLaunch.cs#L6)

```csharp
public sealed class CMakeWorkflowClient : System.IAsyncDisposable
{
    public CMakeWorkflow.Client.Protocol.HostIdentity Host { get; }
    public CMakeWorkflow.Client.Workflows.WorkflowService Workflows { get; }
    public CMakeWorkflow.Client.Experiments.ExperimentService Experiments { get; }
    public CMakeWorkflow.Client.Workflows.ExecutionService Executions { get; }
    public CMakeWorkflow.Client.Workflows.OperationService Operations { get; }
    public CMakeWorkflow.Client.Profiling.ProfileService Profiles { get; }
    public CMakeWorkflow.Client.Recipes.BenchmarkService Benchmarks { get; }
    public CMakeWorkflow.Client.Recipes.RecipeService Recipes { get; }
    public CMakeWorkflow.Client.Workflows.TargetService Targets { get; }
    public CMakeWorkflow.Client.Campaigns.CampaignService Campaigns { get; }
    public CMakeWorkflow.Client.History.HistoryService History { get; }
    public CMakeWorkflow.Client.Toolchains.ToolchainService Toolchains { get; }
    public CMakeWorkflow.Client.Provisioning.HostProvisioningService Provisioning { get; }
    public static System.Threading.Tasks.Task<CMakeWorkflow.Client.CMakeWorkflowClient> ConnectAsync(CMakeWorkflow.Client.ClientOptions options, System.Threading.CancellationToken ct = default);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Client.CMakeWorkflowClient> LaunchAsync(CMakeWorkflow.Client.LaunchOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.ValueTask DisposeAsync();
    public static System.Threading.Tasks.Task<CMakeWorkflow.Client.CMakeWorkflowClient> ConnectSshAsync(CMakeWorkflow.Client.Transport.SshHostOptions options, System.Threading.CancellationToken ct = default);
    public string SshDiagnostics { get; }
    public static System.Threading.Tasks.Task<CMakeWorkflow.Client.CMakeWorkflowClient> ConnectSshNetAsync(CMakeWorkflow.Client.Transport.SshNetHostOptions options, System.Threading.CancellationToken ct = default);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Client.CMakeWorkflowClient> LaunchSshNetAsync(CMakeWorkflow.Client.Transport.SshNetLaunchOptions options, System.Threading.CancellationToken ct = default);
}
```

#### `ClientOptions`

Options for local Host connection establishment.

Source: [src/CMakeWorkflow.Client/ClientOptions.cs](../../src/CMakeWorkflow.Client/ClientOptions.cs#L6)

```csharp
public sealed record ClientOptions(string Endpoint, string Workspace);
```

#### `LaunchOptions`

Options for local Host connection establishment.

Source: [src/CMakeWorkflow.Client/LaunchOptions.cs](../../src/CMakeWorkflow.Client/LaunchOptions.cs#L7)

```csharp
public sealed record LaunchOptions(string Executable, string Workspace, string? Endpoint = null);
```

### Namespace `CMakeWorkflow.Client.Campaigns`

#### `CampaignResult`

Source: [src/CMakeWorkflow.Client/Campaigns/CampaignResult.cs](../../src/CMakeWorkflow.Client/Campaigns/CampaignResult.cs#L3)

```csharp
public sealed record CampaignResult(int SchemaVersion, string Kind, string Status, int ExitCode, string? ArtifactDirectory);
```

#### `CampaignService`

Runs request/connection-scoped Host campaigns; borrows the client lifetime.

Campaigns can execute tools and write corpus/report artifacts. Cancellation/disconnect can leave partial effects. These
methods do not return durable operation handles, promise idempotency or automatically retry/reconnect. All paths are
interpreted on the initialized Host.

Source: [src/CMakeWorkflow.Client/Campaigns/CampaignService.cs](../../src/CMakeWorkflow.Client/Campaigns/CampaignService.cs#L11)

```csharp
public sealed class CampaignService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.CampaignRecoveryStatus> InspectAsync(CMakeWorkflow.Contracts.Workflows.CampaignRecoveryRequest request, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.CampaignRecoveryStatus> ResumeAsync(CMakeWorkflow.Contracts.Workflows.CampaignRecoveryRequest request, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Campaigns.CampaignResult> MutationAsync(CMakeWorkflow.Client.Campaigns.MutationCampaignOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Campaigns.CampaignResult> WeakMemoryAsync(CMakeWorkflow.Client.Campaigns.WeakMemoryCampaignOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Campaigns.CampaignResult> FuzzSeedAsync(CMakeWorkflow.Client.Campaigns.FuzzSeedCampaignOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Campaigns.CampaignResult> FuzzRunAsync(CMakeWorkflow.Client.Campaigns.FuzzRunCampaignOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Campaigns.CampaignResult> FuzzTriageAsync(CMakeWorkflow.Client.Campaigns.FuzzTriageCampaignOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Campaigns.CampaignResult> FuzzMergeAsync(CMakeWorkflow.Client.Campaigns.FuzzMergeCampaignOptions options, System.Threading.CancellationToken ct = default);
}
```

#### `FuzzMergeCampaignOptions`

Source: [src/CMakeWorkflow.Client/Campaigns/FuzzMergeCampaignOptions.cs](../../src/CMakeWorkflow.Client/Campaigns/FuzzMergeCampaignOptions.cs#L3)

```csharp
public sealed record FuzzMergeCampaignOptions(string RunDirectory, string? OutputDirectory = null, bool Coverage = false);
```

#### `FuzzRunCampaignOptions`

Source: [src/CMakeWorkflow.Client/Campaigns/FuzzRunCampaignOptions.cs](../../src/CMakeWorkflow.Client/Campaigns/FuzzRunCampaignOptions.cs#L3)

```csharp
public sealed record FuzzRunCampaignOptions(string BuildDirectory, string Layer, string ResultsDirectory, string? Backend = null, string? CorpusDirectory = null, string? Configuration = null, int DurationSeconds = 60, int InputTimeoutSeconds = 15, int MaxLength = 4096, bool ReplayOnly = false);
```

#### `FuzzSeedCampaignOptions`

Source: [src/CMakeWorkflow.Client/Campaigns/FuzzSeedCampaignOptions.cs](../../src/CMakeWorkflow.Client/Campaigns/FuzzSeedCampaignOptions.cs#L3)

```csharp
public sealed record FuzzSeedCampaignOptions(string Layer, string OutputDirectory);
```

#### `FuzzTriageCampaignOptions`

Source: [src/CMakeWorkflow.Client/Campaigns/FuzzTriageCampaignOptions.cs](../../src/CMakeWorkflow.Client/Campaigns/FuzzTriageCampaignOptions.cs#L3)

```csharp
public sealed record FuzzTriageCampaignOptions(string RunDirectory);
```

#### `MutationCampaignOptions`

Source: [src/CMakeWorkflow.Client/Campaigns/MutationCampaignOptions.cs](../../src/CMakeWorkflow.Client/Campaigns/MutationCampaignOptions.cs#L3)

```csharp
public sealed record MutationCampaignOptions(string SourceDirectory, string? ReportPath = null, string Suite = "all", string Compiler = "c++", string Seed = "496833221358", int Cases = 48, int Steps = 48, int TimeoutSeconds = 30);
```

#### `WeakMemoryCampaignOptions`

Source: [src/CMakeWorkflow.Client/Campaigns/WeakMemoryCampaignOptions.cs](../../src/CMakeWorkflow.Client/Campaigns/WeakMemoryCampaignOptions.cs#L3)

```csharp
public sealed record WeakMemoryCampaignOptions(string SourceDirectory, string RelacyDirectory, string? ReportPath = null, string Protocol = "all", string Compiler = "c++", int TimeoutSeconds = 60);
```

### Namespace `CMakeWorkflow.Client.History`

#### `HistoryArtifact`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L6)

```csharp
public sealed record HistoryArtifact(string RunId, string? NodeId, string Type, string Path, string? Sha256, string? Metadata, bool Available = true);
```

#### `HistoryBuildEnvironment`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L15)

```csharp
public sealed record HistoryBuildEnvironment(string Directory, string? Configuration, string? Generator, string? Compiler, string? CompilerId, string? CompilerVersion, string? Flags, string Fingerprint);
```

#### `HistoryCompareQuery`

Source: [src/CMakeWorkflow.Client/History/HistoryReadQueries.cs](../../src/CMakeWorkflow.Client/History/HistoryReadQueries.cs#L19)

```csharp
public sealed record HistoryCompareQuery(string DatabasePath, string BaselineRunId, string CandidateRunId);
```

#### `HistoryDetail`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L25)

```csharp
public sealed record HistoryDetail(CMakeWorkflow.Client.History.HistoryRun Run, System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryNode> Nodes, System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryMeasurement> Measurements, System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryArtifact> Artifacts);
```

#### `HistoryDetectQuery`

Source: [src/CMakeWorkflow.Client/History/HistoryReadQueries.cs](../../src/CMakeWorkflow.Client/History/HistoryReadQueries.cs#L21)

```csharp
public sealed record HistoryDetectQuery(string DatabasePath, string BaselineRunId, string CandidateRunId, string Metric, string Direction, double MinimumEffectPercent, string? Variant = null, string? Scenario = null, double Alpha = 0.05);
```

#### `HistoryDetection`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L114)

```csharp
public sealed record HistoryDetection(string Metric, string Unit, string? Variant, string? Scenario, string Method, string Status, string Reason, CMakeWorkflow.Client.History.HistoryStats? Baseline, CMakeWorkflow.Client.History.HistoryStats? Candidate, double? AbsoluteChange, double? PercentChange, double? PValue, double? AdjustedPValue, int? Permutations, bool? Exact);
```

#### `HistoryDetectionReport`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L131)

```csharp
public sealed record HistoryDetectionReport(int SchemaVersion, string BaselineRun, string CandidateRun, string Metric, string Direction, double MinimumEffectPercent, double Alpha, string Test, System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryDetection> Results);
```

#### `HistoryDifference`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L101)

```csharp
public sealed record HistoryDifference(string Metric, string Unit, string? Variant, string? Scenario, string Method, string Status, string? Reason, CMakeWorkflow.Client.History.HistoryStats? Baseline, CMakeWorkflow.Client.History.HistoryStats? Candidate, double? AbsoluteChange, double? PercentChange);
```

#### `HistoryHostEnvironment`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L35)

```csharp
public sealed record HistoryHostEnvironment(string? HostId, string? CpuModel, string? Architecture, int? LogicalProcessors, int? AvailableProcessors, int? PhysicalPackages, int? PhysicalCores, string? OperatingSystem, string? KernelVersion, string? Affinity, string? Governor, string? Fingerprint);
```

#### `HistoryMeasurement`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L49)

```csharp
public sealed record HistoryMeasurement(string RunId, string? NodeId, string Metric, string Unit, double Value, string? Variant, string? Scenario, string Source, string Method, int SampleIndex, string? Workload, string? Environment)
{
    public string? Direction { get; init; }
    public CMakeWorkflow.Contracts.Workflows.BenchmarkTrial? BenchmarkTrial { get; init; }
}
```

#### `HistoryMetricsQuery`

Source: [src/CMakeWorkflow.Client/History/HistoryReadQueries.cs](../../src/CMakeWorkflow.Client/History/HistoryReadQueries.cs#L16)

```csharp
public sealed record HistoryMetricsQuery(string DatabasePath, string? RunId = null, string? Metric = null, string? Variant = null, string? Scenario = null);
```

#### `HistoryNode`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L63)

```csharp
public sealed record HistoryNode(string RunId, string Id, string Kind, string Status, double? DurationSeconds, string? Dependencies, string? BuildDirectory, string? Configuration, string? Target);
```

#### `HistoryRun`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L74)

```csharp
public sealed record HistoryRun(string Id, string Directory, string Format, string? Workflow, string? ManifestHash, string? StartedAt, string? FinishedAt, string Status, string? Revision, string SourceHash, bool SourceAvailable = true, string? HostId = null, string? EnvironmentFingerprint = null, CMakeWorkflow.Client.History.HistoryHostEnvironment? Environment = null, System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryBuildEnvironment>? BuildEnvironments = null)
{
    public string? SourceSnapshotId { get; init; }
}
```

#### `HistoryRunPage`

Source: [src/CMakeWorkflow.Client/History/HistoryRunPage.cs](../../src/CMakeWorkflow.Client/History/HistoryRunPage.cs#L4)

```csharp
public sealed record HistoryRunPage(int SchemaVersion, System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryRun> Items, string? NextCursor);
```

#### `HistoryRunsPageQuery`

Browse historical runs newest-first with an opaque workspace-bound cursor.

Importing new runs does not insert them into an existing traversal. Reimports and deletions are not snapshot-isolated.

Source: [src/CMakeWorkflow.Client/History/HistoryReadQueries.cs](../../src/CMakeWorkflow.Client/History/HistoryReadQueries.cs#L10)

```csharp
public sealed record HistoryRunsPageQuery(string DatabasePath, int Limit = 50, string? Status = null, string? Since = null, string? Until = null, string? Workflow = null, string? Variant = null, string? Cursor = null);
```

#### `HistoryRunsQuery`

Source: [src/CMakeWorkflow.Client/History/HistoryReadQueries.cs](../../src/CMakeWorkflow.Client/History/HistoryReadQueries.cs#L4)

```csharp
public sealed record HistoryRunsQuery(string DatabasePath, int Limit = 50, string? Status = null, string? Since = null, string? Until = null, string? Workflow = null, string? Variant = null);
```

#### `HistoryService`

Typed reads, analysis and imports over a Host-owned history database.

Database and run paths are interpreted on the initialized Host. This facade borrows the client lifetime. Cancellation is
request-scoped and RPC failures propagate without automatic reconnect or retry.

Source: [src/CMakeWorkflow.Client/History/HistoryService.cs](../../src/CMakeWorkflow.Client/History/HistoryService.cs#L8)

```csharp
public sealed class HistoryService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.History.HistoryIndexStatus> GetIndexStatusAsync(string operationId, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.History.HistoryIndexStatus> RetryIndexAsync(string operationId, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.History.ImportHistoryResult> ImportAsync(CMakeWorkflow.Client.History.ImportHistoryOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryRun>> RunsAsync(CMakeWorkflow.Client.History.HistoryRunsQuery query, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.History.HistoryRunPage> RunsPageAsync(CMakeWorkflow.Client.History.HistoryRunsPageQuery query, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.History.HistoryDetail> ShowAsync(CMakeWorkflow.Client.History.HistoryShowQuery query, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryMeasurement>> MetricsAsync(CMakeWorkflow.Client.History.HistoryMetricsQuery query, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryMeasurement>> QueryAsync(CMakeWorkflow.Client.History.HistoryMetricsQuery query, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.Client.History.HistoryDifference>> CompareAsync(CMakeWorkflow.Client.History.HistoryCompareQuery query, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.History.HistoryDetectionReport> DetectAsync(CMakeWorkflow.Client.History.HistoryDetectQuery query, System.Threading.CancellationToken ct = default);
}
```

#### `HistoryShowQuery`

Source: [src/CMakeWorkflow.Client/History/HistoryReadQueries.cs](../../src/CMakeWorkflow.Client/History/HistoryReadQueries.cs#L14)

```csharp
public sealed record HistoryShowQuery(string DatabasePath, string RunId);
```

#### `HistoryStats`

Source: [src/CMakeWorkflow.Client/History/HistoryReadModels.cs](../../src/CMakeWorkflow.Client/History/HistoryReadModels.cs#L93)

```csharp
public sealed record HistoryStats(int Count, double Median, double Min, double Max, double Mean, double StandardDeviation);
```

#### `ImportHistoryOptions`

Source: [src/CMakeWorkflow.Client/History/ImportHistoryOptions.cs](../../src/CMakeWorkflow.Client/History/ImportHistoryOptions.cs#L3)

```csharp
public sealed record ImportHistoryOptions(string DatabasePath, string Directory, bool Recursive = false);
```

#### `ImportHistoryResult`

Source: [src/CMakeWorkflow.Client/History/ImportHistoryResult.cs](../../src/CMakeWorkflow.Client/History/ImportHistoryResult.cs#L3)

```csharp
public sealed record ImportHistoryResult(int SchemaVersion, int Imported, int Unchanged, int Skipped);
```

### Namespace `CMakeWorkflow.Client.Profiling`

#### `AnalyzeProfileOptions`

Source: [src/CMakeWorkflow.Client/Profiling/AnalyzeProfileOptions.cs](../../src/CMakeWorkflow.Client/Profiling/AnalyzeProfileOptions.cs#L3)

```csharp
public sealed record AnalyzeProfileOptions(string RunDirectory);
```

#### `AnalyzedProfile`

Source: [src/CMakeWorkflow.Client/Profiling/AnalyzedProfile.cs](../../src/CMakeWorkflow.Client/Profiling/AnalyzedProfile.cs#L3)

```csharp
public sealed record AnalyzedProfile(int SchemaVersion, string RunDirectory, string AnalysisFile);
```

#### `PrepareProfileOptions`

Source: [src/CMakeWorkflow.Client/Profiling/PrepareProfileOptions.cs](../../src/CMakeWorkflow.Client/Profiling/PrepareProfileOptions.cs#L4)

```csharp
public sealed record PrepareProfileOptions(string RequestId, string ResultsDirectory, string Target, System.Collections.Generic.List<CMakeWorkflow.Client.Profiling.ProfileVariantOptions> Variants, int Repeats = 3, double TimeoutSeconds = 300, string Backend = "auto", string Mode = "cpu", string? Configuration = null, string? SourceDirectory = null, string? ConfigurePreset = null, string[]? Arguments = null, string? PmcEvents = null, int? PmcInterval = null, string? MemoryStallEvent = null);
```

#### `PrepareReplayProfileOptions`

Identifies two saved runs and the node to replay. `ResultsDirectory` is the Host directory for the prepared manifest.

Source: [src/CMakeWorkflow.Client/Profiling/PrepareReplayProfileOptions.cs](../../src/CMakeWorkflow.Client/Profiling/PrepareReplayProfileOptions.cs#L4)

```csharp
public sealed record PrepareReplayProfileOptions(string RequestId, string ResultsDirectory, string BaselineDirectory, string CandidateDirectory, string NodeId, string? CaseName = null, int HarnessIndex = 0, string Backend = "auto", double TimeoutSeconds = 300);
```

#### `ProfileService`

Host profile preparation, analysis, historical rendering and replay under the client lifetime.

Paths are interpreted on the Host. Calls propagate cancellation and transport failures without automatic retry. Replay
executes work under the request and connection lifetime. `PrepareReplayAsync` prepares a replay manifest for explicit
durable admission through `Workflows.StartAsync`.

Source: [src/CMakeWorkflow.Client/Profiling/ProfileService.cs](../../src/CMakeWorkflow.Client/Profiling/ProfileService.cs#L11)

```csharp
public sealed class ProfileService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.PreparedWorkflow> PrepareAsync(CMakeWorkflow.Client.Profiling.PrepareProfileOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Profiling.AnalyzedProfile> AnalyzeAsync(CMakeWorkflow.Client.Profiling.AnalyzeProfileOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Profiling.RenderedHistoricalProfile> RenderHistoricalAsync(CMakeWorkflow.Client.Profiling.RenderHistoricalProfileOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.PreparedWorkflow> PrepareReplayAsync(CMakeWorkflow.Client.Profiling.PrepareReplayProfileOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Profiling.ReplayProfileResult> ReplayAsync(CMakeWorkflow.Client.Profiling.ReplayProfileOptions options, System.Threading.CancellationToken ct = default);
}
```

#### `ProfileVariantOptions`

Source: [src/CMakeWorkflow.Client/Profiling/ProfileVariantOptions.cs](../../src/CMakeWorkflow.Client/Profiling/ProfileVariantOptions.cs#L5)

```csharp
public sealed record ProfileVariantOptions(string Name, string BuildDirectory, CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding? Toolchain = null);
```

#### `RenderHistoricalProfileOptions`

Source: [src/CMakeWorkflow.Client/Profiling/RenderHistoricalProfileOptions.cs](../../src/CMakeWorkflow.Client/Profiling/RenderHistoricalProfileOptions.cs#L4)

```csharp
public sealed record RenderHistoricalProfileOptions(string RunDirectory);
```

#### `RenderedHistoricalProfile`

Source: [src/CMakeWorkflow.Client/Profiling/RenderedHistoricalProfile.cs](../../src/CMakeWorkflow.Client/Profiling/RenderedHistoricalProfile.cs#L4)

```csharp
public sealed record RenderedHistoricalProfile(int SchemaVersion, string RunDirectory, string IndexFile, string SamplingSummaryFile, string FramePointerSummaryFile, int FlamegraphCount);
```

#### `ReplayProfileOptions`

Source: [src/CMakeWorkflow.Client/Profiling/ReplayProfileOptions.cs](../../src/CMakeWorkflow.Client/Profiling/ReplayProfileOptions.cs#L3)

```csharp
public sealed record ReplayProfileOptions(string BaselineDirectory, string CandidateDirectory, string NodeId, string ResultsDirectory, string? CaseName = null, int HarnessIndex = 0, string Backend = "auto", double TimeoutSeconds = 300);
```

#### `ReplayProfileResult`

Source: [src/CMakeWorkflow.Client/Profiling/ReplayProfileResult.cs](../../src/CMakeWorkflow.Client/Profiling/ReplayProfileResult.cs#L3)

```csharp
public sealed record ReplayProfileResult(int SchemaVersion, string RunDirectory, string AnalysisFile);
```

### Namespace `CMakeWorkflow.Client.Protocol`

#### `CMakeWorkflowRpcRefusalException`

A stable Host application refusal with a machine-readable code.

Source: [src/CMakeWorkflow.Client/Protocol/RpcRefusals.cs](../../src/CMakeWorkflow.Client/Protocol/RpcRefusals.cs#L8)

```csharp
public sealed class CMakeWorkflowRpcRefusalException(string code, string message, System.Exception inner) : System.Exception
{
    public string Code { get; }
}
```

#### `HostIdentity`

Source: [src/CMakeWorkflow.Client/Protocol/HostIdentity.cs](../../src/CMakeWorkflow.Client/Protocol/HostIdentity.cs#L5)

```csharp
public sealed record HostIdentity(int ProtocolVersion, int ProcessId, string WorkspaceDirectory, string[] Capabilities, System.Text.Json.JsonElement Profiles);
```

#### `RpcErrorData`

Source: [src/CMakeWorkflow.Client/Protocol/RpcErrorData.cs](../../src/CMakeWorkflow.Client/Protocol/RpcErrorData.cs#L3)

```csharp
public sealed record RpcErrorData(string Code, string Message);
```

### Namespace `CMakeWorkflow.Client.Provisioning`

#### `HostApplyFixOptions`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L26)

```csharp
public sealed record HostApplyFixOptions(string OperationId, string PlanId);
```

#### `HostDoctorOptions`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L14)

```csharp
public sealed record HostDoctorOptions(string OperationId, string[] Profiles, string? InstallDirectory = null)
{
    public CMakeWorkflow.Client.Provisioning.HostToolResolutionPolicy? ResolutionPolicy { get; init; }
}
```

#### `HostFixPlan`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L60)

```csharp
public sealed record HostFixPlan(int SchemaVersion, string PlanId, System.DateTimeOffset ExpiresAt, CMakeWorkflow.Client.Provisioning.HostToolingPlan Plan, string? RunDirectory = null, string? RunSnapshot = null);
```

#### `HostFixResult`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L62)

```csharp
public sealed record HostFixResult(int SchemaVersion, string Status, CMakeWorkflow.Client.Provisioning.HostToolingResult? Installation, CMakeWorkflow.Client.Provisioning.HostToolingPlan? Verification, string[] Diagnostics, bool ReadyToResume = false);
```

#### `HostManagedToolRelease`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs)

```csharp
public sealed record HostManagedToolRelease(string Id, string Version, string Platform, string Source, string Sha256, string TreeSha256, string? TarRoot);
```

#### `HostPackageManagerKind`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L11)

```csharp
public enum HostPackageManagerKind
{
    Auto = 0,
    None = 1,
    Apt = 2,
    Pacman = 3,
    Dnf = 4,
    Brew = 5,
    Winget = 6,
}
```

#### `HostPlanFixOptions`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L19)

```csharp
public sealed record HostPlanFixOptions(string[] Profiles, string? InstallDirectory = null, CMakeWorkflow.Client.Provisioning.HostPackageManagerKind PackageManager = Auto, bool AllowFallback = true, string? RunDirectory = null, CMakeWorkflow.Client.Provisioning.HostVisualStudioSetupOptions? VisualStudio = null)
{
    public CMakeWorkflow.Client.Provisioning.HostToolResolutionPolicy? ResolutionPolicy { get; init; }
}
```

#### `HostProvisioningService`

Host-side tool inspection and explicit, single-use fix-plan execution.

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningService.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningService.cs#L6)

```csharp
public sealed class HostProvisioningService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Provisioning.HostToolingPlan> DoctorAsync(CMakeWorkflow.Client.Provisioning.HostDoctorOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Provisioning.HostFixPlan> PlanFixAsync(CMakeWorkflow.Client.Provisioning.HostPlanFixOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Provisioning.HostFixResult> ApplyFixAsync(CMakeWorkflow.Client.Provisioning.HostApplyFixOptions options, System.Threading.CancellationToken ct = default);
}
```

#### `HostToolPlatform`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L8)

```csharp
public enum HostToolPlatform
{
    Linux = 0,
    MacOS = 1,
    Windows = 2,
}
```

#### `HostToolResolutionPolicy`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs)

```csharp
public enum HostToolResolutionPolicy
{
    AllowSystem = 0,
    ManagedOnly = 1,
}
```

#### `HostToolStatus`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L28)

```csharp
public sealed record HostToolStatus(string Id, string DisplayName, bool Installed, string? Command, string? Version, string? MinimumVersion, string? Diagnostic)
{
    public string? Resolution { get; init; }
    public string? Origin { get; init; }
    public string? Sha256 { get; init; }
    public string? SystemResolution { get; init; }
    public string? SystemVersion { get; init; }
}
```

#### `HostToolingPlan`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L36)

```csharp
public sealed record HostToolingPlan(int SchemaVersion, CMakeWorkflow.Client.Provisioning.HostToolPlatform Platform, string[] Profiles, string InstallDirectory, CMakeWorkflow.Client.Provisioning.HostPackageManagerKind PackageManager, bool Ready, System.Collections.Generic.List<CMakeWorkflow.Client.Provisioning.HostToolStatus> Tools, System.Collections.Generic.List<CMakeWorkflow.Client.Provisioning.HostToolingStep> Steps)
{
    public CMakeWorkflow.Client.Provisioning.HostToolResolutionPolicy? ResolutionPolicy { get; init; }
}
```

#### `HostToolingResult`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L46)

```csharp
public sealed record HostToolingResult(int SchemaVersion, bool Success, string[] Ready, string[] Failed, string[] Diagnostics);
```

#### `HostToolingStep`

Source: [src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs](../../src/CMakeWorkflow.Client/Provisioning/HostProvisioningModels.cs#L30)

```csharp
public sealed record HostToolingStep(string Tool, string Method, string? Executable, string[] Arguments, string? Source, string? Diagnostic)
{
    public CMakeWorkflow.Client.Provisioning.HostManagedToolRelease? Release { get; init; }
}
```

#### `SshNetHostProvisioner`

Opt-in deployment of an already published Linux Host. Builds a deterministic plan, checks an explicit approval digest,
uploads via pinned SFTP, verifies bytes on the remote machine and atomically activates a versioned directory. Never
invokes sudo or installs system packages. No persistent Host is killed. The exclusive directory lock fails closed after
a crashed installer: remove it manually only after confirming that no installer is still running.

Source: [src/CMakeWorkflow.Client/Provisioning/SshNetHostProvisioner.cs](../../src/CMakeWorkflow.Client/Provisioning/SshNetHostProvisioner.cs#L16)

```csharp
public static class SshNetHostProvisioner
{
    public static CMakeWorkflow.Client.Provisioning.SshNetProvisionPlan Plan(CMakeWorkflow.Client.Provisioning.SshNetProvisionOptions options, System.Threading.CancellationToken ct = default);
    public static CMakeWorkflow.Client.Provisioning.SshNetProvisionReceipt Apply(CMakeWorkflow.Client.Provisioning.SshNetProvisionOptions options, string approvedSha256, System.Threading.CancellationToken ct = default);
}
```

#### `SshNetProvisionFile`

Source: [src/CMakeWorkflow.Client/Provisioning/SshNetProvisionOptions.cs](../../src/CMakeWorkflow.Client/Provisioning/SshNetProvisionOptions.cs#L12)

```csharp
public sealed record SshNetProvisionFile(string RelativePath, string Sha256, long Size);
```

#### `SshNetProvisionOptions`

Explicit, user-scoped Linux Host installation over authenticated SSH.NET.

Source: [src/CMakeWorkflow.Client/Provisioning/SshNetProvisionOptions.cs](../../src/CMakeWorkflow.Client/Provisioning/SshNetProvisionOptions.cs#L4)

```csharp
public sealed record SshNetProvisionOptions(string Host, string Username, string PrivateKeyPath, string HostKeySha256, string Workspace, string PublishDirectory, string InstallRoot, string RuntimeIdentifier)
{
    public int Port { get; init; }
    public System.TimeSpan ConnectionTimeout { get; init; }
}
```

#### `SshNetProvisionPlan`

Read-only plan. Approval binds host identity, target, RID and every local file hash.

Source: [src/CMakeWorkflow.Client/Provisioning/SshNetProvisionOptions.cs](../../src/CMakeWorkflow.Client/Provisioning/SshNetProvisionOptions.cs#L15)

```csharp
public sealed record SshNetProvisionPlan(string ApprovalSha256, string RuntimeIdentifier, string RemoteArchitecture, string InstallRoot, string ReleaseDirectory, string Executable, bool AlreadyActive, string[] ToolProbes, CMakeWorkflow.Client.Provisioning.SshNetProvisionFile[] Files);
```

#### `SshNetProvisionReceipt`

Source: [src/CMakeWorkflow.Client/Provisioning/SshNetProvisionOptions.cs](../../src/CMakeWorkflow.Client/Provisioning/SshNetProvisionOptions.cs#L28)

```csharp
public sealed record SshNetProvisionReceipt(string ApprovalSha256, string ReleaseDirectory, string Executable, bool AlreadyActive);
```

### Namespace `CMakeWorkflow.Client.Recipes`

#### `BenchmarkService`

Prepares benchmark recipes on the connected Host; borrows the client lifetime.

Source: [src/CMakeWorkflow.Client/Recipes/BenchmarkService.cs](../../src/CMakeWorkflow.Client/Recipes/BenchmarkService.cs#L4)

```csharp
public sealed class BenchmarkService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Recipes.PreparedBenchmark> PrepareAsync(CMakeWorkflow.Client.Recipes.PrepareBenchmarkOptions options, System.Threading.CancellationToken ct = default);
}
```

#### `PrepareBenchmarkMatrixOptions`

Inputs for commit-once Host recipe preparation.

Source: [src/CMakeWorkflow.Client/Recipes/PrepareBenchmarkMatrixOptions.cs](../../src/CMakeWorkflow.Client/Recipes/PrepareBenchmarkMatrixOptions.cs#L9)

```csharp
public sealed record PrepareBenchmarkMatrixOptions(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.BenchmarkMatrixRecipeV1 Recipe);
```

#### `PrepareBenchmarkOptions`

Inputs for commit-once Host recipe preparation.

Source: [src/CMakeWorkflow.Client/Recipes/PrepareBenchmarkOptions.cs](../../src/CMakeWorkflow.Client/Recipes/PrepareBenchmarkOptions.cs#L9)

```csharp
public sealed record PrepareBenchmarkOptions(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.BenchmarkRecipeV1 Recipe);
```

#### `PrepareBuildMatrixOptions`

Inputs for commit-once Host recipe preparation.

Source: [src/CMakeWorkflow.Client/Recipes/PrepareBuildMatrixOptions.cs](../../src/CMakeWorkflow.Client/Recipes/PrepareBuildMatrixOptions.cs#L9)

```csharp
public sealed record PrepareBuildMatrixOptions(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.BuildMatrixRecipeV1 Recipe);
```

#### `PrepareProfileRecipeOptions`

Inputs for commit-once Host recipe preparation.

Source: [src/CMakeWorkflow.Client/Recipes/PrepareProfileRecipeOptions.cs](../../src/CMakeWorkflow.Client/Recipes/PrepareProfileRecipeOptions.cs#L9)

```csharp
public sealed record PrepareProfileRecipeOptions(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.ProfileRecipeV1 Recipe);
```

#### `PrepareTestMatrixOptions`

Inputs for commit-once Host recipe preparation.

Source: [src/CMakeWorkflow.Client/Recipes/PrepareTestMatrixOptions.cs](../../src/CMakeWorkflow.Client/Recipes/PrepareTestMatrixOptions.cs#L9)

```csharp
public sealed record PrepareTestMatrixOptions(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.TestMatrixRecipeV1 Recipe);
```

#### `PreparedBenchmark`

Prepared Host manifest evidence; does not imply admission or execution.

Source: [src/CMakeWorkflow.Client/Recipes/PreparedBenchmark.cs](../../src/CMakeWorkflow.Client/Recipes/PreparedBenchmark.cs#L7)

```csharp
public sealed record PreparedBenchmark(int SchemaVersion, string Manifest, string ManifestSha256);
```

#### `PreparedRecipe`

Prepared Host manifest evidence; does not imply admission or execution.

Source: [src/CMakeWorkflow.Client/Recipes/PreparedRecipe.cs](../../src/CMakeWorkflow.Client/Recipes/PreparedRecipe.cs#L7)

```csharp
public sealed record PreparedRecipe(int SchemaVersion, string Manifest, string ManifestSha256);
```

#### `RecipeService`

Prepares typed recipes into immutable Host manifest files.

All paths belong to the initialized Host workspace. Preparation persists a request binding before the manifest. An
interrupted write may leave that binding or the manifest committed; retry explicitly with the same request and output.
Conflicting committed bytes are refused. Preparation neither executes nodes nor admits a durable workflow operation.
This facade borrows the client lifetime and does not automatically reconnect or retry.

Source: [src/CMakeWorkflow.Client/Recipes/RecipeService.cs](../../src/CMakeWorkflow.Client/Recipes/RecipeService.cs#L10)

```csharp
public sealed class RecipeService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Recipes.PreparedRecipe> PrepareProfileAsync(CMakeWorkflow.Client.Recipes.PrepareProfileRecipeOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Recipes.PreparedRecipe> PrepareTestMatrixAsync(CMakeWorkflow.Client.Recipes.PrepareTestMatrixOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Recipes.PreparedRecipe> PrepareBuildMatrixAsync(CMakeWorkflow.Client.Recipes.PrepareBuildMatrixOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Recipes.PreparedRecipe> PrepareBenchmarkMatrixAsync(CMakeWorkflow.Client.Recipes.PrepareBenchmarkMatrixOptions options, System.Threading.CancellationToken ct = default);
}
```

### Namespace `CMakeWorkflow.Client.Toolchains`

#### `DeveloperEnvironmentRequest`

Source: [src/CMakeWorkflow.Client/Toolchains/DeveloperEnvironmentRequest.cs](../../src/CMakeWorkflow.Client/Toolchains/DeveloperEnvironmentRequest.cs#L3)

```csharp
public sealed record DeveloperEnvironmentRequest(string EnvironmentProfileId, string HostArchitecture = "x64", string TargetArchitecture = "x64", string? WindowsSdkVersion = null, string? ToolsetVersion = null);
```

#### `DeveloperEnvironmentSnapshot`

Source: [src/CMakeWorkflow.Client/Toolchains/DeveloperEnvironmentSnapshot.cs](../../src/CMakeWorkflow.Client/Toolchains/DeveloperEnvironmentSnapshot.cs#L4)

```csharp
public sealed record DeveloperEnvironmentSnapshot(int SchemaVersion, string EnvironmentProfileId, string HostArchitecture, string TargetArchitecture, string Fingerprint, System.Collections.Generic.Dictionary<string, string> VisibleVariables, System.Collections.Generic.List<string> Diagnostics);
```

#### `ToolchainCandidate`

Source: [src/CMakeWorkflow.Client/Toolchains/ToolchainCandidate.cs](../../src/CMakeWorkflow.Client/Toolchains/ToolchainCandidate.cs#L4)

```csharp
public sealed record ToolchainCandidate(string Id, string Role, string Flavor, string Provider, string Path, string? Version = null, string? VisualStudioInstanceId = null, string? EnvironmentProfileId = null);
```

#### `ToolchainInventory`

Source: [src/CMakeWorkflow.Client/Toolchains/ToolchainInventory.cs](../../src/CMakeWorkflow.Client/Toolchains/ToolchainInventory.cs#L4)

```csharp
public sealed record ToolchainInventory(int SchemaVersion, string Platform, System.Collections.Generic.List<CMakeWorkflow.Client.Toolchains.VisualStudioInstance> VisualStudio, System.Collections.Generic.List<CMakeWorkflow.Client.Toolchains.ToolchainCandidate> Candidates, System.Collections.Generic.List<string> Diagnostics);
```

#### `ToolchainResolution`

Source: [src/CMakeWorkflow.Client/Toolchains/ToolchainResolution.cs](../../src/CMakeWorkflow.Client/Toolchains/ToolchainResolution.cs#L4)

```csharp
public sealed record ToolchainResolution(int SchemaVersion, string Status, CMakeWorkflow.Client.Toolchains.ToolchainCandidate? CMake, CMakeWorkflow.Client.Toolchains.ToolchainCandidate? Ninja, CMakeWorkflow.Client.Toolchains.ToolchainCandidate? Compiler, CMakeWorkflow.Client.Toolchains.ToolchainCandidate? Sdk, string? EnvironmentProfileId, System.Collections.Generic.List<string> Diagnostics);
```

#### `ToolchainSelection`

Source: [src/CMakeWorkflow.Client/Toolchains/ToolchainSelection.cs](../../src/CMakeWorkflow.Client/Toolchains/ToolchainSelection.cs#L5)

```csharp
public sealed record ToolchainSelection(string? CMakeCandidateId = null, string? NinjaCandidateId = null, string? CompilerCandidateId = null, string? SdkCandidateId = null, string? EnvironmentProfileId = null, string Generator = "Ninja");
```

#### `ToolchainService`

Host-local toolchain inspection facade borrowing the client lifetime.

Queries do not establish future tool availability or reserve candidates. Workflow admission resolves IDs afresh.
Cancellation affects the query only; the SDK does not reconnect or retry automatically.

Source: [src/CMakeWorkflow.Client/Toolchains/ToolchainService.cs](../../src/CMakeWorkflow.Client/Toolchains/ToolchainService.cs#L8)

```csharp
public sealed class ToolchainService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Toolchains.ToolchainInventory> DiscoverAsync(System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Toolchains.ToolchainResolution> ResolveAsync(CMakeWorkflow.Client.Toolchains.ToolchainSelection selection, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Toolchains.DeveloperEnvironmentSnapshot> InspectEnvironmentAsync(CMakeWorkflow.Client.Toolchains.DeveloperEnvironmentRequest request, System.Threading.CancellationToken ct = default);
}
```

#### `VisualStudioInstance`

Source: [src/CMakeWorkflow.Client/Toolchains/VisualStudioInstance.cs](../../src/CMakeWorkflow.Client/Toolchains/VisualStudioInstance.cs#L3)

```csharp
public sealed record VisualStudioInstance(string Id, string Name, string Version, string InstallationPath, string? DeveloperCommandPath);
```

### Namespace `CMakeWorkflow.Client.Transport`

#### `SshConnectionException`

SSH transport failed before a usable Host connection was established.

Source: [src/CMakeWorkflow.Client/Transport/SshConnectionException.cs](../../src/CMakeWorkflow.Client/Transport/SshConnectionException.cs#L5)

```csharp
public sealed class SshConnectionException(string message, string diagnostics, int? exitCode, System.Exception inner) : System.IO.IOException
{
    public string Diagnostics { get; }
    public int? ExitCode { get; }
}
```

#### `SshHostOptions`

Connects to an independently running Linux Host via the installed OpenSSH client.

All remote paths refer to the remote filesystem. No files are synchronized.

Source: [src/CMakeWorkflow.Client/Transport/SshHostOptions.cs](../../src/CMakeWorkflow.Client/Transport/SshHostOptions.cs#L5)

```csharp
public sealed record SshHostOptions(string Destination, string Endpoint, string Workspace)
{
    public string RemoteExecutable { get; init; }
    public string SshExecutable { get; init; }
    public System.TimeSpan ConnectionTimeout { get; init; }
}
```

#### `SshNetHostOptions`

A direct SSH.NET connection to a persistent Linux Host, without spawning OpenSSH. The caller must pin the server host
key and provide a private-key file.

Source: [src/CMakeWorkflow.Client/Transport/SshNetHostOptions.cs](../../src/CMakeWorkflow.Client/Transport/SshNetHostOptions.cs#L7)

```csharp
public sealed record SshNetHostOptions(string Host, string Username, string PrivateKeyPath, string HostKeySha256, string Endpoint, string Workspace)
{
    public int Port { get; init; }
    public string RemoteExecutable { get; init; }
    public System.TimeSpan ConnectionTimeout { get; init; }
}
```

#### `SshNetLaunchOptions`

Launch a private, single-session Linux Host on an SSH.NET exec channel. Unlike a persistent Host connection, disposing
this client stops its Host and cancels any work still running there. It does not deploy the executable.

Source: [src/CMakeWorkflow.Client/Transport/SshNetLaunchOptions.cs](../../src/CMakeWorkflow.Client/Transport/SshNetLaunchOptions.cs#L8)

```csharp
public sealed record SshNetLaunchOptions(string Host, string Username, string PrivateKeyPath, string HostKeySha256, string Workspace)
{
    public int Port { get; init; }
    public string RemoteExecutable { get; init; }
    public System.TimeSpan ConnectionTimeout { get; init; }
}
```

### Namespace `CMakeWorkflow.Client.Experiments`

#### `ExperimentPlanner`, `ExperimentPlanOptions` and `ExperimentHost`

Source [ExperimentPlanner.cs](../../src/CMakeWorkflow.Client/Experiments/ExperimentPlanner.cs).
The planner requires Git on a Linux or macOS controller and publishes the same bundle as the CLI.

```csharp
public static class ExperimentPlanner
{
    public static Task<PreparedExperimentPlan> CreateAsync(ExperimentPlanOptions options, string storeDirectory, CancellationToken ct = default);
}
public sealed record ExperimentPlanOptions(string Repository, string Revision, ExperimentHost Host)
{
    public string? ConfigurePreset { get; init; }
    public string? Configuration { get; init; }
    public IReadOnlyList<string> BuildTargets { get; init; }
    public string? BenchmarkTarget { get; init; }
    public int Repeats { get; init; }
    public IReadOnlyList<string> BenchmarkArguments { get; init; }
    public bool Profile { get; init; }
    public bool Vcpkg { get; init; }
    public ExperimentPlacement? Placement { get; init; }
}
public sealed record ExperimentHost(string Destination, string Workspace, string Endpoint, string Executable = "cmakeworkflow",
    string? Username = null, string? KeyFile = null, string? HostKeySha256 = null, int Port = 22)
{
    public Task<CMakeWorkflowClient> ConnectAsync(CancellationToken ct = default);
}
```

#### `ExperimentService` and `PreparedExperimentPlan`

Sources [ExperimentService.cs](../../src/CMakeWorkflow.Client/Experiments/ExperimentService.cs) and
[PreparedExperimentPlan.cs](../../src/CMakeWorkflow.Client/Experiments/PreparedExperimentPlan.cs).

```csharp
public sealed class ExperimentService(CMakeWorkflowClient client)
{
    public Task<ExperimentHostResources> InspectResourcesAsync(bool managedClang = false, CancellationToken ct = default);
    public Task VerifyPlacementAsync(ExperimentPlacement placement, CancellationToken ct = default);
    public static Task<PreparedExperimentPlan> ReadPlanAsync(string planPath, string approvedId, CancellationToken ct = default);
    public Task<ExperimentDependencyResult> PrepareDependenciesAsync(PreparedExperimentPlan plan, string? approvalSha256 = null, CancellationToken ct = default);
    public Task VerifyDependenciesAsync(PreparedExperimentPlan plan, CancellationToken ct = default);
    public Task<WorkflowOperation> StartApprovedAsync(PreparedExperimentPlan plan, CancellationToken ct = default);
    public Task<WorkflowOperation> FindAsync(PreparedExperimentPlan plan, CancellationToken ct = default);
    public Task<ExperimentStageReceipt> StageAsync(ExperimentStageRequest request, string archivePath, CancellationToken ct = default);
}
public sealed class PreparedExperimentPlan
{
    public string Id { get; }
    public string Repository { get; }
    public string RequestedRef { get; }
    public ExperimentHost Host { get; }
    public string PlanPath { get; }
    public string Manifest { get; }
    public int SourceFileCount { get; }
    public string Commit { get; }
    public string Workspace { get; }
    public string ArchivePath { get; }
    public string SourceSnapshotId { get; }
    public string ManifestSha256 { get; }
    public string RequestId { get; }
    public ExperimentPlacement? Placement { get; }
    public string? DependencyPlanSha256 { get; }
}
```

### Namespace `CMakeWorkflow.Client.Workflows`

#### `BuildContextObservation`

Source: [src/CMakeWorkflow.Client/Workflows/BuildContextObservation.cs](../../src/CMakeWorkflow.Client/Workflows/BuildContextObservation.cs#L4)

```csharp
public sealed record BuildContextObservation(string BuildDirectory, string State, string Freshness, string PresetState, string? SourceDirectory, string? Generator, bool? MultiConfig, System.Collections.Generic.IReadOnlyList<string> Configurations, string? IndexFile, string? IndexHash, string? CMakeExecutable, string? CTestExecutable, bool HasCodeModel, bool HasCacheReply, System.Collections.Generic.IReadOnlyList<string> Toolchains, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Client.Workflows.TargetObservation> Targets, System.Collections.Generic.IReadOnlyList<string> Diagnostics, CMakeWorkflow.Client.Workflows.ConfigureObservation? ManagedConfigure);
```

#### `CancellationReceipt`

Result of a durable cancellation-intent mutation.

Requested=true is not proof of stopped workers or a terminal canceled outcome. Revision belongs to cancellation intent
and is independent of recovery reconciliation revisions.

Source: [src/CMakeWorkflow.Client/Workflows/CancellationReceipt.cs](../../src/CMakeWorkflow.Client/Workflows/CancellationReceipt.cs#L12)

```csharp
public sealed record CancellationReceipt(string OperationId, string State, long Revision, bool Requested);
```

#### `ConfigureObservation`

Source: [src/CMakeWorkflow.Client/Workflows/BuildContextObservation.cs](../../src/CMakeWorkflow.Client/Workflows/BuildContextObservation.cs#L29)

```csharp
public sealed record ConfigureObservation(string State, System.DateTimeOffset At, string BuildDirectory, string SourceDirectory, string? Preset, string? IndexFile, string? IndexHash, int? ExitCode, string? Executable, string? WorkingDirectory, System.Collections.Generic.IReadOnlyList<string> Arguments);
```

#### `EventPage`

Bounded operation journal page using an exclusive sequence cursor.

An empty page does not imply terminal state. The journal is audit evidence, not a recovery checkpoint.

Source: [src/CMakeWorkflow.Client/Workflows/EventPage.cs](../../src/CMakeWorkflow.Client/Workflows/EventPage.cs#L15)

```csharp
public sealed record EventPage(string OperationId, long AfterSequence, long NextSequence, bool HasMore, System.Collections.Generic.List<System.Text.Json.JsonElement> Events);
```

#### `ExecutionService`

Domain-qualified execution facade borrowing the client connection.

Source: [src/CMakeWorkflow.Client/Workflows/ExecutionService.cs](../../src/CMakeWorkflow.Client/Workflows/ExecutionService.cs#L5)

```csharp
public sealed class ExecutionService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.DotNet.DotNetProjectInspection> InspectDotNetProjectsAsync(CMakeWorkflow.Contracts.DotNet.DotNetProjectQuery query, System.Threading.CancellationToken cancellationToken = default);
    public System.Threading.Tasks.Task<System.Text.Json.JsonElement> GetReportAsync(string operationId, System.Threading.CancellationToken cancellationToken = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.WorkflowOperation> StartAsync(CMakeWorkflow.Client.Workflows.ExecutionStartOptions options, System.Threading.CancellationToken cancellationToken = default);
}
```

#### `ExecutionStartOptions`

Domain-qualified durable admission parameters, interpreted on the Host.

Paths and hashes refer to the Host filesystem; the SDK sends them unchanged. Save ClientRequestId before submission.
Acceptance is not proof of dispatch or completion.

Source: [src/CMakeWorkflow.Client/Workflows/ExecutionStartOptions.cs](../../src/CMakeWorkflow.Client/Workflows/ExecutionStartOptions.cs#L15)

```csharp
public sealed record ExecutionStartOptions(string Domain, string ClientRequestId, string Manifest, string ManifestSha256, int Jobs, string ResultsDirectory);
```

#### `OperationArtifactChunk`

One byte range; callers must verify the assembled file against the catalog SHA-256.

Source: [src/CMakeWorkflow.Client/Workflows/OperationArtifactContracts.cs](../../src/CMakeWorkflow.Client/Workflows/OperationArtifactContracts.cs#L44)

```csharp
public sealed record OperationArtifactChunk(string ArtifactId, long Offset, long TotalSize, long LastWriteUtcTicks, byte[] Content, bool Eof);
```

#### `OperationArtifactInfo`

Finalized file evidence; artifact IDs are opaque and scoped to the operation.

Source: [src/CMakeWorkflow.Client/Workflows/OperationArtifactContracts.cs](../../src/CMakeWorkflow.Client/Workflows/OperationArtifactContracts.cs#L26)

```csharp
public sealed record OperationArtifactInfo(string ArtifactId, string Kind, string? NodeId, string RelativePath, long Size, long LastWriteUtcTicks, string Sha256);
```

#### `OperationArtifactList`

Catalog of verified finalized run files.

Source: [src/CMakeWorkflow.Client/Workflows/OperationArtifactContracts.cs](../../src/CMakeWorkflow.Client/Workflows/OperationArtifactContracts.cs#L33)

```csharp
public sealed record OperationArtifactList(string OperationId, string ReportSha256, System.Collections.Generic.List<CMakeWorkflow.Client.Workflows.OperationArtifactInfo> Artifacts)
{
    public int? NextCandidateOffset { get; init; }
}
```

#### `OperationNodeView`

Verified terminal node evidence; fields may be unavailable for nodes that never executed.

Source: [src/CMakeWorkflow.Client/Workflows/OperationOverview.cs](../../src/CMakeWorkflow.Client/Workflows/OperationOverview.cs#L39)

```csharp
public sealed record OperationNodeView(string Id, string Kind, string Status, System.Collections.Generic.List<string> Dependencies, System.DateTimeOffset? StartedAt, System.DateTimeOffset? FinishedAt, int? ExitCode, string? Error, string? Stdout, string? Stderr);
```

#### `OperationOverview`

Read-only domain-neutral projection backed by verified terminal evidence.

Before finalization, Nodes is empty and report-derived nullable fields are null; this does not mean the DAG is empty.
Even finalized reports may omit domain-specific environment/timing details.

Source: [src/CMakeWorkflow.Client/Workflows/OperationOverview.cs](../../src/CMakeWorkflow.Client/Workflows/OperationOverview.cs#L20)

```csharp
public sealed record OperationOverview(int SchemaVersion, CMakeWorkflow.Client.Workflows.OperationSnapshot Operation, bool IsFinalized, string? RunDirectory, string? ReportSha256, System.DateTimeOffset? StartedAt, System.DateTimeOffset? FinishedAt, string? Error, string? HostId, string? EnvironmentFingerprint, System.Collections.Generic.List<CMakeWorkflow.Client.Workflows.OperationNodeView> Nodes)
{
    public string? SourceSnapshotId { get; init; }
}
```

#### `OperationPage`

Bounded page of durable operations, newest first.

Source: [src/CMakeWorkflow.Client/Workflows/OperationQuery.cs](../../src/CMakeWorkflow.Client/Workflows/OperationQuery.cs#L19)

```csharp
public sealed record OperationPage(int SchemaVersion, System.Collections.Generic.List<CMakeWorkflow.Client.Workflows.OperationSnapshot> Items, string? NextCursor);
```

#### `OperationQuery`

Workspace operation filter and keyset cursor.

A cursor excludes later admissions, but state transitions are not snapshot-isolated.

Source: [src/CMakeWorkflow.Client/Workflows/OperationQuery.cs](../../src/CMakeWorkflow.Client/Workflows/OperationQuery.cs#L12)

```csharp
public sealed record OperationQuery(int Limit = 50, string? State = null, string? Domain = null, string? Cursor = null);
```

#### `OperationReportSnapshot`

Verified operation-bound terminal CMake report.

Source: [src/CMakeWorkflow.Client/Workflows/OperationReportSnapshot.cs](../../src/CMakeWorkflow.Client/Workflows/OperationReportSnapshot.cs#L10)

```csharp
public sealed record OperationReportSnapshot(int SchemaVersion, string RunDirectory, string Revision, System.Text.Json.JsonElement Report);
```

#### `OperationService`

Queries durable operations in the initialized Host workspace.

Handles borrow the client and do not own remote execution. Calls do not automatically retry or reconnect.

Source: [src/CMakeWorkflow.Client/Workflows/OperationService.cs](../../src/CMakeWorkflow.Client/Workflows/OperationService.cs#L7)

```csharp
public sealed class OperationService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationPage> ListAsync(CMakeWorkflow.Client.Workflows.OperationQuery? query = null, System.Threading.CancellationToken ct = default);
    public CMakeWorkflow.Client.Workflows.WorkflowOperation GetHandle(string operationId);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationOverview> GetOverviewAsync(string operationId, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationSnapshot> GetAsync(string operationId, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationSnapshot> FindAsync(string clientRequestId, System.Threading.CancellationToken ct = default);
}
```

#### `OperationSnapshot`

Durable operation state projection, not a live worker snapshot.

Terminal states are succeeded, failed and canceled. cancel_requested records intent only. accepted_not_dispatched and
dispatch_authorized describe admission; authorized does not prove a process started.

Source: [src/CMakeWorkflow.Client/Workflows/OperationSnapshot.cs](../../src/CMakeWorkflow.Client/Workflows/OperationSnapshot.cs#L15)

```csharp
public sealed record OperationSnapshot(string WorkspaceId, string OperationId, string ClientRequestId, string Kind, string State, string ManifestSha256, string ManifestBaseDirectory)
{
    public bool CanceledBeforeDispatch { get; init; }
    public bool? IsScheduledOnHost { get; init; }
}
```

#### `PrepareTargetOptions`

Source: [src/CMakeWorkflow.Client/Workflows/PrepareTargetOptions.cs](../../src/CMakeWorkflow.Client/Workflows/PrepareTargetOptions.cs#L5)

```csharp
public sealed record PrepareTargetOptions(string RequestId, string ResultsDirectory, string Action, string BuildDirectory, string? Target = null, string? SecondTarget = null, string? Configuration = null, string[]? Arguments = null, string[]? SecondArguments = null, CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding? Toolchain = null);
```

#### `PreparedWorkflow`

Host-side manifest preparation result; no operation has been started.

Source: [src/CMakeWorkflow.Client/Workflows/PreparedWorkflow.cs](../../src/CMakeWorkflow.Client/Workflows/PreparedWorkflow.cs#L10)

```csharp
public sealed record PreparedWorkflow(int SchemaVersion, string Manifest, string ManifestSha256, string ResultsDirectory);
```

#### `RecoverySnapshot`

Durable recovery evidence and operator decision for an operation.

Null fields indicate evidence or decisions not recorded; they do not prove absence of external effects. Recovery
revision is separate from cancellation-intent revision.

Source: [src/CMakeWorkflow.Client/Workflows/RecoverySnapshot.cs](../../src/CMakeWorkflow.Client/Workflows/RecoverySnapshot.cs#L17)

```csharp
public sealed record RecoverySnapshot(string OperationId, string AcceptanceState, string? TerminalState, bool CancellationRequested, string? RunDirectory, string? CheckpointSha256, string? Decision, long Revision, string? Note);
```

#### `StartWorkflowOptions`

Immutable durable workflow admission inputs interpreted on the connected Host.

Identical normalized request identities under one ID return the same acceptance; conflicting reuse fails. Cancellation
or a missing reply does not establish rejection. Persist the ID and find it in the same workspace.

Source: [src/CMakeWorkflow.Client/Workflows/StartWorkflowOptions.cs](../../src/CMakeWorkflow.Client/Workflows/StartWorkflowOptions.cs#L13)

```csharp
public sealed record StartWorkflowOptions(string ClientRequestId, string Manifest, string ManifestSha256, int Jobs, string ResultsDirectory)
{
    public System.Collections.Generic.IReadOnlyList<string>? Only { get; init; }
    public CMakeWorkflow.Contracts.History.HistoryPolicy? HistoryPolicy { get; init; }
}
```

#### `TargetObservation`

Source: [src/CMakeWorkflow.Client/Workflows/BuildContextObservation.cs](../../src/CMakeWorkflow.Client/Workflows/BuildContextObservation.cs#L25)

```csharp
public sealed record TargetObservation(string Name, string Configuration, string Type, string? Executable, string Evidence);
```

#### `TargetResolution`

Source: [src/CMakeWorkflow.Client/Workflows/TargetResolution.cs](../../src/CMakeWorkflow.Client/Workflows/TargetResolution.cs#L4)

```csharp
public sealed record TargetResolution(int SchemaVersion, string BuildDirectory, string Target, string? Configuration, string Executable);
```

#### `TargetService`

Prepares Host target workflows without admitting execution; borrows the client lifetime.

Source: [src/CMakeWorkflow.Client/Workflows/TargetService.cs](../../src/CMakeWorkflow.Client/Workflows/TargetService.cs#L4)

```csharp
public sealed class TargetService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.BuildContextObservation> InspectContextAsync(string buildDirectory, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.TargetResolution> ResolveAsync(string buildDirectory, string target, string? configuration = null, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.PreparedWorkflow> PrepareAsync(CMakeWorkflow.Client.Workflows.PrepareTargetOptions options, System.Threading.CancellationToken ct = default);
}
```

#### `WorkflowEvent`

Source: [src/CMakeWorkflow.Client/Workflows/WorkflowEvent.cs](../../src/CMakeWorkflow.Client/Workflows/WorkflowEvent.cs#L5)

```csharp
public sealed record WorkflowEvent(long Sequence, string Kind, System.Text.Json.JsonElement Data);
```

#### `WorkflowOperation`

Non-owning durable operation handle bound to a client connection.

Creating or abandoning a handle has no remote effect. Dispose/reconnect the client separately. All tokens cancel
individual RPCs, polling or local transfer work; they do not request durable operation cancellation. Use
RequestCancellationAsync for that separate mutation. No method implicitly reconnects or resubmits a workflow.

Source: [src/CMakeWorkflow.Client/Workflows/WorkflowOperation.cs](../../src/CMakeWorkflow.Client/Workflows/WorkflowOperation.cs#L11)

```csharp
public sealed class WorkflowOperation(CMakeWorkflow.Client.CMakeWorkflowClient client, string operationId)
{
    public string OperationId { get; }
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationSnapshot> GetSnapshotAsync(System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationOverview> GetOverviewAsync(System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationReportSnapshot> GetReportAsync(System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationArtifactList> ListArtifactsAsync(System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationArtifactList> ListArtifactPageAsync(int candidateOffset = 0, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationArtifactChunk> ReadArtifactChunkAsync(CMakeWorkflow.Client.Workflows.OperationArtifactInfo artifact, long offset, int count = 65536, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<string> DownloadArtifactAsync(CMakeWorkflow.Client.Workflows.OperationArtifactInfo artifact, string destinationPath, System.IProgress<long>? progress = null, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.CancellationReceipt> RequestCancellationAsync(long expectedRevision, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.RecoverySnapshot> InspectRecoveryAsync(System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.RecoverySnapshot> ReconcileAsync(long revision, string decision, string note, bool confirmedQuiescent, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.RecoverySnapshot> AdmitResumeAsync(long revision, bool confirmedQuiescent, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.RecoverySnapshot> ExecuteResumeAsync(long revision, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.EventPage> ReadEventsAsync(long afterSequence = 0, int limit = 100, System.Threading.CancellationToken ct = default);
    public System.Collections.Generic.IAsyncEnumerable<System.Text.Json.JsonElement> WatchEventsAsync(long afterSequence = 0, System.TimeSpan? pollInterval = null, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.OperationSnapshot> WaitForCompletionAsync(System.TimeSpan? pollInterval = null, System.Threading.CancellationToken ct = default);
}
```

#### `WorkflowPreflightDiagnostic`

One planner diagnostic; does not establish future runtime availability.

Source: [src/CMakeWorkflow.Client/Workflows/WorkflowPreflight.cs](../../src/CMakeWorkflow.Client/Workflows/WorkflowPreflight.cs#L19)

```csharp
public sealed record WorkflowPreflightDiagnostic(string Severity, string Message);
```

#### `WorkflowPreflightNode`

Observed prospective node and its admission diagnostics.

Source: [src/CMakeWorkflow.Client/Workflows/WorkflowPreflight.cs](../../src/CMakeWorkflow.Client/Workflows/WorkflowPreflight.cs#L32)

```csharp
public sealed record WorkflowPreflightNode(string Id, string Kind, string Target, string BuildDirectory, string? Configuration, System.Collections.Generic.List<string> Dependencies, System.Collections.Generic.List<string> Resources, bool Exclusive, string ObservedState, System.Collections.Generic.List<CMakeWorkflow.Client.Workflows.WorkflowPreflightDiagnostic> Diagnostics);
```

#### `WorkflowPreflightOptions`

Read-only preflight inputs using exact bytes on the connected Host.

Passing preflight does not reserve trees or authorize dispatch. Explicit durable start rechecks manifest identity.
Canceling this read does not create or cancel a workflow operation.

Source: [src/CMakeWorkflow.Client/Workflows/WorkflowPreflight.cs](../../src/CMakeWorkflow.Client/Workflows/WorkflowPreflight.cs#L13)

```csharp
public sealed record WorkflowPreflightOptions(string Manifest, string ManifestSha256, int Jobs, string ResultsDirectory)
{
    public System.Collections.Generic.IReadOnlyList<string>? Only { get; init; }
    public CMakeWorkflow.Contracts.History.HistoryPolicy? HistoryPolicy { get; init; }
}
```

#### `WorkflowPreflightResult`

Read-only preflight evidence suitable for explicit start request construction.

Valid reflects this observation only. The result is neither execution admission nor a reservation. Changes in manifest
bytes or Host environment may invalidate later admission.

Source: [src/CMakeWorkflow.Client/Workflows/WorkflowPreflight.cs](../../src/CMakeWorkflow.Client/Workflows/WorkflowPreflight.cs#L53)

```csharp
public sealed record WorkflowPreflightResult(int SchemaVersion, string Manifest, string ManifestSha256, int Jobs, string ResultsDirectory, bool Valid, System.Collections.Generic.List<CMakeWorkflow.Client.Workflows.WorkflowPreflightNode> Nodes)
{
    public System.Collections.Generic.IReadOnlyList<string>? Only { get; init; }
    public CMakeWorkflow.Contracts.History.HistoryPolicy? HistoryPolicy { get; init; }
    public CMakeWorkflow.Client.Workflows.StartWorkflowOptions CreateStartOptions(string clientRequestId);
}
```

#### `WorkflowService`

`PrepareManifestAsync(ReadOnlyMemory<byte>, string, string, string, CancellationToken)` publishes exact bytes on the connected Host for preflight.

Workflow planning and admission facade borrowing the client connection.

Paths are Host filesystem paths and are sent unchanged, including over SSH. Calls do not automatically reconnect or
retry. Preflight is advisory; start rechecks admission requirements.

Source: [src/CMakeWorkflow.Client/Workflows/WorkflowService.cs](../../src/CMakeWorkflow.Client/Workflows/WorkflowService.cs#L12)

```csharp
public sealed class WorkflowService(CMakeWorkflow.Client.CMakeWorkflowClient client)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.ExperimentStageReceipt> StageExperimentAsync(CMakeWorkflow.Contracts.Workflows.ExperimentStageRequest request, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.WorkflowOperation> StartAsync(CMakeWorkflow.Client.Workflows.StartWorkflowOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.WorkflowPreflightResult> PreflightAsync(CMakeWorkflow.Client.Workflows.WorkflowPreflightOptions options, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.WorkflowPreflightResult> PreflightAsync(CMakeWorkflow.Client.Recipes.PreparedRecipe prepared, int jobs, string resultsDirectory, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.WorkflowPreflightResult> PreflightAsync(CMakeWorkflow.Client.Recipes.PreparedBenchmark prepared, int jobs, string resultsDirectory, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.Client.Workflows.WorkflowPreflightResult> PreflightAsync(CMakeWorkflow.Client.Workflows.PreparedWorkflow prepared, int jobs, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<System.Text.Json.JsonElement> PlanAsync(string manifest, System.Threading.CancellationToken ct = default);
}
```

## CMakeWorkflow.Contracts

### Namespace `CMakeWorkflow.Contracts.Builders`

#### `BuildNodeRef`

A typed reference usable as the source of a run or profile node.

Source: [src/CMakeWorkflow.Contracts/Builders/BuildNodeRef.cs](../../src/CMakeWorkflow.Contracts/Builders/BuildNodeRef.cs#L8)

```csharp
public readonly record struct BuildNodeRef(string Id)
{
    public static implicit operator CMakeWorkflow.Contracts.Builders.WorkflowNodeRef(CMakeWorkflow.Contracts.Builders.BuildNodeRef value);
}
```

#### `WorkflowBuilder`

Builds schema-v2 workflow documents in memory. Never invokes CMake, the Host, or the filesystem. The planner remains
authoritative for target metadata, paths and execution admission.

Source: [src/CMakeWorkflow.Contracts/Builders/WorkflowBuilder.cs](../../src/CMakeWorkflow.Contracts/Builders/WorkflowBuilder.cs#L11)

```csharp
public sealed class WorkflowBuilder
{
    public static CMakeWorkflow.Contracts.Builders.WorkflowBuilder Create();
    public CMakeWorkflow.Contracts.Builders.WorkflowBuilder Context(string name, System.Action<CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder> configure);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeRef Inspect(string id, string context, System.Action<CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder>? configure = null);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeRef Configure(string id, string context, System.Action<CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder>? configure = null);
    public CMakeWorkflow.Contracts.Builders.BuildNodeRef BuildTarget(string id, string context, string target, System.Action<CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder>? configure = null);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeRef Invoke(string id, string context, string target, System.Action<CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder>? configure = null);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeRef Run(string id, CMakeWorkflow.Contracts.Builders.BuildNodeRef from, System.Action<CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder>? configure = null);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeRef Profile(string id, CMakeWorkflow.Contracts.Builders.BuildNodeRef from, System.Action<CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder>? configure = null);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeRef CTest(string id, string context, CMakeWorkflow.Contracts.Builders.BuildNodeRef afterBuild, System.Action<CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder>? configure = null);
    public CMakeWorkflow.Contracts.Workflows.WorkflowDocument ToDocument();
}
```

#### `WorkflowContextBuilder`

Mutable fluent adapter over a workflow DTO.

Methods only modify the supplied DTO and return this builder. They perform no execution or persistence. The caller owns
the DTO; planning remains authoritative for semantic validation.

Source: [src/CMakeWorkflow.Contracts/Builders/WorkflowContextBuilder.cs](../../src/CMakeWorkflow.Contracts/Builders/WorkflowContextBuilder.cs#L12)

```csharp
public sealed class WorkflowContextBuilder(CMakeWorkflow.Contracts.Workflows.WorkflowContext context)
{
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder BuildDirectory(string path);
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder SourceDirectory(string path);
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder Configuration(string name);
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder ConfigurePreset(string name);
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder Generator(string name);
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder AdoptExisting();
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder Managed();
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder Observe();
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder AllowUnverified();
    public CMakeWorkflow.Contracts.Builders.WorkflowContextBuilder Toolchain(CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding binding);
}
```

#### `WorkflowNodeBuilder`

Mutable fluent adapter over a workflow DTO.

Methods only modify the supplied DTO and return this builder. They perform no execution or persistence. The caller owns
the DTO; planning remains authoritative for semantic validation.

Source: [src/CMakeWorkflow.Contracts/Builders/WorkflowNodeBuilder.cs](../../src/CMakeWorkflow.Contracts/Builders/WorkflowNodeBuilder.cs#L12)

```csharp
public sealed class WorkflowNodeBuilder(CMakeWorkflow.Contracts.Workflows.WorkflowNode node, CMakeWorkflow.Contracts.Builders.WorkflowBuilder owner)
{
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder DependsOn(params CMakeWorkflow.Contracts.Builders.WorkflowNodeRef[] prerequisites);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder Arguments(params string[] values);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder Timeout(System.TimeSpan value);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder Resource(string name);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder Exclusive();
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder WorkingDirectory(string path);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder Environment(string name, string value);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder Option(string name, string value);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder HarnessDirectory(string path);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder TestRegex(string regex);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder LabelRegex(string regex);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder RequireCpuSet(string cpuSet);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder RequireProfiler(string backend, string mode, string? eventSource = null);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder Input(string path, string? sha256 = null, bool snapshot = false);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder InputFrom(CMakeWorkflow.Contracts.Builders.WorkflowNodeRef producer, string artifact, string? path = null);
    public CMakeWorkflow.Contracts.Builders.WorkflowNodeBuilder Output(string name, string path, string root = "manifest", bool fresh = false);
}
```

#### `WorkflowNodeRef`

A reference to a previously declared node. It is not a running operation.

Source: [src/CMakeWorkflow.Contracts/Builders/WorkflowNodeRef.cs](../../src/CMakeWorkflow.Contracts/Builders/WorkflowNodeRef.cs#L6)

```csharp
public readonly record struct WorkflowNodeRef(string Id);
```

### Namespace `CMakeWorkflow.Contracts.History`

Source: [History policy](../../src/CMakeWorkflow.Contracts/History/HistoryPolicy.cs) and
[indexing status](../../src/CMakeWorkflow.Contracts/History/HistoryIndexStatus.cs).

```csharp
public sealed record HistoryPolicy(CMakeWorkflow.Contracts.History.HistoryPolicyMode Mode, string? DatabasePath = null);
public enum HistoryPolicyMode { None, Disabled, Default, ExplicitDatabase }
public sealed record HistoryIndexStatus(string OperationId, CMakeWorkflow.Contracts.History.HistoryIndexState State, string? DatabasePath, System.DateTimeOffset? UpdatedAt, string? DiagnosticCode);
public enum HistoryIndexState { Disabled, AwaitingFinalization, Pending, Indexing, Indexed, Failed }
```

### Namespace `CMakeWorkflow.Contracts.Recipes`

#### `BenchmarkAxisV1`

One argument axis in a Cartesian benchmark matrix.

Names and flags must be unique in the recipe. Each value contributes a literal flag/value pair. The DTO itself performs
no I/O or validation; recipe builders enforce these requirements.

Source: [src/CMakeWorkflow.Contracts/Recipes/BenchmarkAxisV1.cs](../../src/CMakeWorkflow.Contracts/Recipes/BenchmarkAxisV1.cs#L15)

```csharp
public sealed record BenchmarkAxisV1(string Name, string Flag, string[] Values)
{
    public string? Role { get; init; }
}
```

#### `BenchmarkMatrixRecipeV1`

Cartesian argument matrix with serialized timing runs after all variant builds.

Kind is benchmark-matrix. Requires 1..32 distinct variants, 0..8 axes, repeats 1..1000, and at most 4096 nodes including
builds. ExecutionOrder is sequential or round-robin; round-robin reverses variant order on even repetitions. The DTO
itself performs no I/O or validation; recipe builders enforce these requirements.

Source: [src/CMakeWorkflow.Contracts/Recipes/BenchmarkMatrixRecipeV1.cs](../../src/CMakeWorkflow.Contracts/Recipes/BenchmarkMatrixRecipeV1.cs#L22)

```csharp
public sealed record BenchmarkMatrixRecipeV1(string Kind, int SchemaVersion, CMakeWorkflow.Contracts.Recipes.BuildVariantV1[] Variants, string Target, int Repeats, double TimeoutSeconds, string[] FixedArguments, CMakeWorkflow.Contracts.Recipes.BenchmarkAxisV1[] Axes, string ExecutionOrder)
{
    public CMakeWorkflow.Contracts.Workflows.BenchmarkMetrics? Metrics { get; init; }
}
```

#### `BenchmarkRecipeV1`

Build followed by a serial chain of timing runs.

Kind is benchmark. Repeats is 1..1000. The recipe can adopt an existing tree or configure a managed tree with
`SourceDirectory` and `ConfigurePreset`. See [compiler cache profiles](../en/toolchains/compiler-cache.md).

Source: [src/CMakeWorkflow.Contracts/Recipes/BenchmarkRecipeV1.cs](../../src/CMakeWorkflow.Contracts/Recipes/BenchmarkRecipeV1.cs#L22)

```csharp
public sealed record BenchmarkRecipeV1(string Kind, int SchemaVersion, string BuildDirectory, string Target, string? Configuration, int Repeats, double TimeoutSeconds, string[] Arguments)
{
    public CMakeWorkflow.Contracts.Workflows.BenchmarkMetrics? Metrics { get; init; }
    public string? CompilerCacheProfile { get; init; }
    public string? SourceDirectory { get; init; }
    public string? ConfigurePreset { get; init; }
}
```

#### `BuildMatrixRecipeV1`

Build every target in every variant without adding artificial ordering dependencies.

Kind is build-matrix. Requires 1..32 unique variants with distinct build trees, unique targets, and at most 512 expanded
nodes. The DTO itself performs no I/O or validation; recipe builders enforce these requirements.

Source: [src/CMakeWorkflow.Contracts/Recipes/BuildMatrixRecipeV1.cs](../../src/CMakeWorkflow.Contracts/Recipes/BuildMatrixRecipeV1.cs#L16)

```csharp
public sealed record BuildMatrixRecipeV1(string Kind, int SchemaVersion, CMakeWorkflow.Contracts.Recipes.BuildVariantV1[] Variants, string[] Targets);
```

#### `BuildVariantV1`

Named build-tree variant used by matrix recipes.

Variant names match [a-z][a-z0-9_]* and must be unique within the recipe. The DTO itself performs no I/O or validation;
recipe builders enforce these requirements.

Source: [src/CMakeWorkflow.Contracts/Recipes/BuildVariantV1.cs](../../src/CMakeWorkflow.Contracts/Recipes/BuildVariantV1.cs#L15)

```csharp
public sealed record BuildVariantV1(string Name, string BuildDirectory, string? Configuration = null)
{
    public string? CompilerCacheProfile { get; init; }
}
```

#### `ProfileRecipeV1`

Build and time variants, then capture profiler evidence.

Kind is profile. Requires 1..32 variants and 1..100 repetitions. Timing runs wait for all builds and are serialized. A
configure preset requires exactly one variant and an absolute source directory; otherwise existing trees are adopted.
The DTO itself performs no I/O or validation; recipe builders enforce these requirements.

Source: [src/CMakeWorkflow.Contracts/Recipes/ProfileRecipeV1.cs](../../src/CMakeWorkflow.Contracts/Recipes/ProfileRecipeV1.cs#L26)

```csharp
public sealed record ProfileRecipeV1(string Kind, int SchemaVersion, CMakeWorkflow.Contracts.Recipes.ProfileVariant[] Variants, string Target, string? Configuration, int Repeats, double TimeoutSeconds, string[] Arguments, string Backend, string Mode, string Platform, string? SourceDirectory = null, string? ConfigurePreset = null, string? PmcEvents = null, int? PmcInterval = null, string? MemoryStallEvent = null);
```

#### `ProfileVariant`

Named build-tree variant used for timing and profile capture.

Names match [a-z][a-z0-9_]*; names and normalized build directories must be distinct in a profile recipe. The DTO itself
performs no I/O or validation; recipe builders enforce these requirements.

Source: [src/CMakeWorkflow.Contracts/Recipes/ProfileVariant.cs](../../src/CMakeWorkflow.Contracts/Recipes/ProfileVariant.cs#L14)

```csharp
public sealed record ProfileVariant(string Name, string BuildDirectory);
```

#### `TestMatrixGroupV1`

Named CTest selection with exactly one non-null filter.

The selected regex must be nonempty, contain no NUL, and pass regex validation. The DTO itself performs no I/O or
validation; recipe builders enforce these requirements.

Source: [src/CMakeWorkflow.Contracts/Recipes/TestMatrixGroupV1.cs](../../src/CMakeWorkflow.Contracts/Recipes/TestMatrixGroupV1.cs#L15)

```csharp
public sealed record TestMatrixGroupV1(string Name, string? TestRegex = null, string? LabelRegex = null);
```

#### `TestMatrixRecipeV1`

Build once, then execute filtered CTest groups.

Kind is test-matrix. Requires 1..64 uniquely named groups. Parallel groups depend on the build; sequential groups form a
chain. The DTO itself performs no I/O or validation; recipe builders enforce these requirements.

Source: [src/CMakeWorkflow.Contracts/Recipes/TestMatrixRecipeV1.cs](../../src/CMakeWorkflow.Contracts/Recipes/TestMatrixRecipeV1.cs#L20)

```csharp
public sealed record TestMatrixRecipeV1(string Kind, int SchemaVersion, string BuildDirectory, string Target, string? Configuration, CMakeWorkflow.Contracts.Recipes.TestMatrixGroupV1[] Groups, string ExecutionOrder, double TimeoutSeconds);
```

### Namespace `CMakeWorkflow.Contracts.Workflows`

#### Campaign recovery

`CampaignService.InspectAsync` reads the retained state of the selected trial. `ResumeAsync` acquires the campaign writer lease and uses the same trial identity to continue execution or publication. Both operations return a disposition, the affected operation when known, evidence paths and any blocking reason. A committed intent with an unknown external outcome keeps its original evidence and requires reconciliation.

Source [CampaignRecovery.cs](../../src/CMakeWorkflow.Contracts/Workflows/CampaignRecovery.cs).

```csharp
public enum CampaignRecoveryState
{
    Admitted, UnknownExternalOutcome, CommittedOutcome, PartialDomainEvidence,
    PublishedResult, Terminal, InvalidEvidence
}
public enum CampaignRecoveryAction
{
    VerifyAndContinue, PreserveForReconciliation, PublishCompletion, RestoreProjection, RepairEvidence
}
public sealed record CampaignRecoveryRequest(string RunDirectory, string TrialId);
public sealed record CampaignRecoveryStatus(string TrialId, string? Campaign,
    CampaignRecoveryState State, CampaignRecoveryAction Action, string? Operation,
    System.Collections.Generic.IReadOnlyList<string> Evidence, string? Reason, string? TerminalStatus = null);
```

#### `BenchmarkMetricField` and `BenchmarkMetrics`

Optional declarations for extracting numeric fields from a benchmark run's JSON stdout.

Source: [src/CMakeWorkflow.Contracts/Workflows/BenchmarkMetrics.cs](../../src/CMakeWorkflow.Contracts/Workflows/BenchmarkMetrics.cs)

```csharp
public sealed record BenchmarkMetricField(string Path, string Name, string Unit, string Direction);
public sealed record BenchmarkMetrics(string Source, string Format, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Contracts.Workflows.BenchmarkMetricField> Fields);
```

#### `BenchmarkAxisCoordinate` and `BenchmarkTrial`

Resolved recipe axes, baseline variant, and execution order for a generated matrix run.

Sources: [BenchmarkAxisCoordinate.cs](../../src/CMakeWorkflow.Contracts/Workflows/BenchmarkAxisCoordinate.cs), [BenchmarkTrial.cs](../../src/CMakeWorkflow.Contracts/Workflows/BenchmarkTrial.cs)

```csharp
public sealed record BenchmarkAxisCoordinate(string Name, string Flag, string Value, string? Role);
public sealed record BenchmarkTrial(string BaselineVariant, string ExecutionOrder, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Contracts.Workflows.BenchmarkAxisCoordinate> Axes);
```

#### Experiment dependency contracts

Source [ExperimentDependencies.cs](../../src/CMakeWorkflow.Contracts/Workflows/ExperimentDependencies.cs).

```csharp
public sealed record ExperimentDependencyRequest(string ExperimentId, string Commit, string SourceSnapshotId,
    string ManifestSha256, string PlanSha256, string? ApprovalSha256, bool VerifyInstalled);
public sealed record ExperimentDependencyResult(string PlanSha256, string Plan, string? InstalledTreeSha256)
{
    public string? DownloadTreeSha256 { get; init; }
}
```

#### Experiment resource contracts

Source [ExperimentResources.cs](../../src/CMakeWorkflow.Contracts/Workflows/ExperimentResources.cs).

```csharp
public sealed record ExperimentResourceRequest(bool ManagedClang);
public sealed record ExperimentHostResources(string Architecture, int AvailableProcessors,
    string? ManagedCompilerVersion, string? ManagedToolchainFingerprint);
public sealed record ExperimentPlacement(string Name, int MinProcessors, ExperimentHostResources Resources);
```

#### Experiment source transfer contracts

Bounded experiment staging on a Linux Host. See [Git experiments](../en/workflows/experiments.md).

Source [ExperimentStage.cs](../../src/CMakeWorkflow.Contracts/Workflows/ExperimentStage.cs).

```csharp
/// <summary>One regular file in a bounded, source-only experiment upload.</summary>
public sealed record ExperimentSourceFile(string Path, string Base64);

/// <summary>Exact manifest text and source files to publish under a workspace-owned experiment ID.</summary>
public sealed record ExperimentStageRequest(string ExperimentId, string SourceSnapshotId,
    string ManifestSha256, string Manifest, IReadOnlyList<ExperimentSourceFile> Files)
{
    public ExperimentSourceBundle? Bundle { get; init; }

    public const int MaximumSourceBytes = 8 * 1024 * 1024;
    public const int MaximumFiles = 2048;
    public const int MaximumManifestCharacters = 262144;
}

/// <summary>Verified remote paths and content identities. Staging does not admit execution.</summary>
public sealed record ExperimentStageReceipt(string Manifest, string ManifestSha256, string SourceSnapshotId);

/// <summary>Identity and limits of an experiment ZIP upload.</summary>
public sealed record ExperimentSourceBundle(string Sha256, long Size, int FileCount)
{
    public const int MaximumFiles = 16384;
    public const long MaximumSourceBytes = 512L * 1024 * 1024;
    public const long MaximumArchiveBytes = MaximumSourceBytes + (40L * 1024 * 1024);
    public const int MaximumFileBytes = 128 * 1024 * 1024;
    // ZIP external attributes: Unix regular-file type and 0644/0755 permissions.
    public const int RegularFile = unchecked((int)0x81A40000);
    public const int ExecutableFile = unchecked((int)0x81ED0000);
    public const int ChunkBytes = 512 * 1024;
}

/// <summary>Append a bounded source chunk or query the saved offset with empty data.</summary>
public sealed record ExperimentSourceChunk(string ExperimentId, string Sha256, long Size, long Offset, ReadOnlyMemory<byte> Data);
```

#### `ProcessResourceUsage`

Source: [src/CMakeWorkflow.Contracts/Workflows/ProcessResourceUsage.cs](../../src/CMakeWorkflow.Contracts/Workflows/ProcessResourceUsage.cs)

```csharp
public sealed record ProcessResourceUsage(int SchemaVersion, string Scope, string Method, int SampleIntervalMilliseconds, int Samples, long? PeakRssBytes, double? CpuSeconds);
```

#### `WorkflowArtifactInput`

Input evidence from a filesystem path or a named producer output.

At least Path or From must be supplied. From requires Artifact and adds a DAG dependency. Artifact without From is
invalid. Evidence is checked before execution; an optional hash constrains expected bytes.

Source: [src/CMakeWorkflow.Contracts/Workflows/WorkflowArtifactInput.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowArtifactInput.cs#L10)

```csharp
public sealed class WorkflowArtifactInput
{
    public string? Path { get; set; }
    public string? Sha256 { get; set; }
    public string? From { get; set; }
    public string? Artifact { get; set; }
    public bool Snapshot { get; set; }
}
```

#### `WorkflowArtifactOutput`

Named output evidence captured after a node succeeds.

Names must be unique within the producer. Inspect nodes cannot declare outputs. A declaration records and validates
files; it does not make an external command transactional.

Source: [src/CMakeWorkflow.Contracts/Workflows/WorkflowArtifactOutput.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowArtifactOutput.cs#L10)

```csharp
public sealed class WorkflowArtifactOutput
{
    public string Name { get; set; }
    public string Path { get; set; }
    public string Root { get; set; }
    public bool Fresh { get; set; }
}
```

#### `WorkflowContext`

Requested CMake build-tree identity and ownership policy.

A context describes one native build tree. Planning observes its current state; this DTO does not configure it. Managed
mode permits explicit configure nodes; adopt mode accepts an existing tree under the provenance policy. Null optional
fields mean no explicit request or expectation, rather than an empty string.

Source: [src/CMakeWorkflow.Contracts/Workflows/WorkflowContext.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowContext.cs#L11)

```csharp
public sealed class WorkflowContext
{
    public string BuildDirectory { get; set; }
    public string? Configuration { get; set; }
    public string? ConfigurePreset { get; set; }
    public string? SourceDirectory { get; set; }
    public string? Mode { get; set; }
    public string? Generator { get; set; }
    public string ProvenancePolicy { get; set; }
    public CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding? Toolchain { get; set; }
    public string? CompilerCacheProfile { get; set; }
    public CMakeWorkflow.Contracts.Workflows.WorkflowVariantBinding? BuildVariant { get; set; }
}
```

#### `WorkflowVariantBinding`

References an approved Project SDK configuration lock in the context source tree.
Both values are lowercase SHA-256 digests.

Source [WorkflowVariantBinding.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowVariantBinding.cs).

```csharp
public sealed record WorkflowVariantBinding(string Id, string LockSha256);
```

#### `WorkflowManifestPreparation` and `WorkflowManifestPreparationReceipt`

Bounded manifest delivery request and immutable Host receipt.
[WorkflowManifestPreparation.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowManifestPreparation.cs)

#### `WorkflowDefinitionJson`

Source-generated serialization metadata for the workflow manifest and its DTOs.
[WorkflowDefinitionJson.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowDefinitionJson.cs)

#### `WorkflowDocument`

Mutable serialized workflow definition; construction alone does not validate or execute it.

Schema versions 1 and 2 are supported. Context keys and node IDs are case-sensitive. The planner validates the whole
DAG, including unselected branches; dependencies must exist and be acyclic. Collections and their elements must remain
non-null. Paths are interpreted on the execution host.

Source: [src/CMakeWorkflow.Contracts/Workflows/WorkflowDocument.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowDocument.cs#L13)

```csharp
public sealed class WorkflowDocument
{
    public int SchemaVersion { get; set; }
    public System.Collections.Generic.Dictionary<string, CMakeWorkflow.Contracts.Workflows.WorkflowContext> Contexts { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.Contracts.Workflows.WorkflowNode> Nodes { get; set; }
}
```

#### `WorkflowExecutionConstraints`

Optional execution requirements checked before external dispatch.

CPU affinity applies only to run/profile nodes; profiler requirements apply only to profile nodes. Null means no
corresponding requirement. Inspect nodes cannot request execution constraints.

Source: [src/CMakeWorkflow.Contracts/Workflows/WorkflowExecutionConstraints.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowExecutionConstraints.cs#L10)

```csharp
public sealed class WorkflowExecutionConstraints
{
    public string? CpuSet { get; set; }
    public CMakeWorkflow.Contracts.Workflows.WorkflowProfilerRequirement? Profiler { get; set; }
}
```

#### `WorkflowNode`

One DAG node with kind-specific execution and evidence requirements.

Kinds are inspect, configure, build, invoke, run, profile, profile_snapshot and ctest. IDs must be unique. Run/profile
inherit context and target from a build node through From. `profile_snapshot` requires schema version 2 and pins an
executable by absolute path and SHA-256. DependsOn, From and producer artifact references
contribute dependencies. A node runs only after its prerequisites succeed. Collections must be non-null; construction
does not validate kind-specific combinations. After interruption, a persisted running intent is uncertain evidence and
must not be blindly re-executed.

Source: [src/CMakeWorkflow.Contracts/Workflows/WorkflowNode.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowNode.cs#L15)

```csharp
public sealed class WorkflowNode
{
    public string Id { get; set; }
    public string Kind { get; set; }
    public string? Context { get; set; }
    public string? Target { get; set; }
    public string? From { get; set; }
    public string? SnapshotExecutable { get; set; }
    public string? SnapshotSha256 { get; set; }
    public System.Collections.Generic.List<string> DependsOn { get; set; }
    public System.Collections.Generic.List<string> Arguments { get; set; }
    public CMakeWorkflow.Contracts.Workflows.BenchmarkMetrics? Metrics { get; init; }
    public CMakeWorkflow.Contracts.Workflows.BenchmarkTrial? BenchmarkTrial { get; init; }
    public string? WorkingDirectory { get; set; }
    public System.Collections.Generic.Dictionary<string, string> Environment { get; set; }
    public System.Collections.Generic.Dictionary<string, string> Options { get; set; }
    public string? HarnessDirectory { get; set; }
    public string? TestRegex { get; set; }
    public string? LabelRegex { get; set; }
    public System.Collections.Generic.List<string> Resources { get; set; }
    public bool Exclusive { get; set; }
    public double? TimeoutSeconds { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.Contracts.Workflows.WorkflowArtifactInput> Inputs { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.Contracts.Workflows.WorkflowArtifactOutput> Outputs { get; set; }
    public CMakeWorkflow.Contracts.Workflows.WorkflowExecutionConstraints? Constraints { get; set; }
    public bool ActionCache { get; set; }
}
```

#### `WorkflowProfilerRequirement`

Explicit profiler capability requirement for a profile node.

Backend and Mode must match the node options; backend auto is not a concrete requirement. The profiling extension must
verify the requested capability before capture.

Source: [src/CMakeWorkflow.Contracts/Workflows/WorkflowProfilerRequirement.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowProfilerRequirement.cs#L10)

```csharp
public sealed class WorkflowProfilerRequirement
{
    public string Backend { get; set; }
    public string Mode { get; set; }
    public string? EventSource { get; set; }
}
```

#### `WorkflowToolchainBinding`

Host-local toolchain identity requests; candidate IDs are never executable paths.

The execution host resolves IDs afresh and validates build-tree identity before dispatch. Null candidate/profile IDs
leave that selection unspecified.

Source: [src/CMakeWorkflow.Contracts/Workflows/WorkflowToolchainBinding.cs](../../src/CMakeWorkflow.Contracts/Workflows/WorkflowToolchainBinding.cs#L22)

```csharp
public sealed record WorkflowToolchainBinding(string? CMakeCandidateId = null, string? NinjaCandidateId = null, string? CompilerCandidateId = null, string? SdkCandidateId = null, string? EnvironmentProfileId = null, string Generator = "Ninja", string HostArchitecture = "x64", string TargetArchitecture = "x64")
{
    public string? EnvironmentLockSha256 { get; init; }
    public string? VcpkgProjectSha256 { get; init; }
}
```


## Source formatting

- `CMakeWorkflow.CMake.Quality.SourceFormatting.RunAsync(FormatRequest, CancellationToken)` checks, applies or diffs selected files in a local workspace. `FormatRequest` carries mode, languages, file scope, tool policy and execution limits.
- `CMakeWorkflow.Developer.ClangTools.FormatAsync(FormatRequest, FormatTarget, …)` uses the existing CMake File API target metadata for C/C++ formatting.
- `CMakeWorkflow.Scripting.Workflow.FormatCheck(id, context, language, after, managedOnly)` declares a schema-v2 workflow gate. Its structured report is a standard workflow stdout artifact.
- `CMakeWorkflow.Contracts.Workflows.FormatResult`, `FormatFile`, `FormatInvocation`, `FormatToolIdentity` and `FormatReportJson` expose results, selected tool provenance and AOT-safe report deserialization.

## Standalone native provisioning

The `CMakeWorkflow.Tooling.Provisioning` namespace exposes `NativeToolchainOptions`, `NativeCompiler`, `NativeSdkPolicy`, `NativeToolchainProbe`, `NativeToolchainVerification` and `NativeToolchainLockReceipt`. `NativeToolchainProvisioning` exposes discovery, planning, approved apply, reconciliation, installed verification and typed lock publication. `ArtifactSource` and `ArtifactSourceKind` describe alternate acquisition locations, accepted by native discovery and an overload of `ToolingService.CreateProvisioningEngine`. The provisioning engine also exposes `BindInstalledAsync`.

`ProvisioningTarget.Triple`, `ProvisioningCandidate.Origin` and `CompatibleTargets`, `ProvisioningRequirement.VersionRange`, `Origin`, `PreferredProvider` and `AllowProviderFallback`, and `ProvisioningRequest.PreferInstalled` extend the existing standalone plan contract. Existing plan JSON omits these properties at their default values. See [native provisioning](../en/toolchains/native-toolchain-provisioning.md).


`VerifiedLocalNativeBundle` identifies an operator-reviewed local archive. `PortableMsvcProvider.Register` and `ManagedAppleSdkProvider.Register` return trusted engine registrations for that archive. `ProvisioningContributionKind.VerificationFile` identifies system files included in a verified native execution fingerprint.

## Node.js workflows

The Client execution facade provides `InspectNodeProjectsAsync(NodeProjectQuery)`,
`StartNodeAsync(PreparedWorkflow, clientRequestId, jobs, historyPolicy, cancellationToken)`,
and `GetNodeReportAsync(operationId)`. The additive `node/inspect` capability reports
projects and optional managed toolchain selection on the Host. Use the existing
workflow preparation, operation, artifact, and History facades after admission.

`CMakeWorkflow.Contracts.Node` includes typed workflow and step definitions,
operation and restore policies, input and output declarations, VS Code operation
settings, verified outcome projections, external test discovery, attempts and
coverage, and test comparison. `CMakeWorkflow.Scripting` exposes `Workflow.Node`,
`Workflow.ComposeNode` and `WorkflowManifest.ToNodeDefinition` for reusable typed
composition. See the [Node.js workflow reference](../en/toolchains/node-workflows.md).

## Docker preview

`CMakeWorkflow.Contracts.Docker` exposes DockerOperationKind, DockerExecutionSpec, ComposeProject, DockerWorkflowStep, DockerWorkflowDefinition, DockerWorkflowPreparation and DockerWorkflowJson (explicit JSON file interoperability). WorkflowService.PrepareDockerAsync stages a canonical binary graph through the additive `workflow/prepareDocker` typed RPC. Its receipt contains the binary source SHA-256, not the JSON export hash. Workflow.ComposeDocker and WorkflowManifest.ToDockerDefinition support scripting.

DockerExecutionSpec.InspectOperationId and ComposeLabels select a prior dispatch for ListOwnedContainers, ListOwnedNetworks and ListOwnedVolumes. See [restart inventory](../en/workflows/docker.md#inventory-after-a-restart).

P14 also adds DockerBackend, DockerExecutionSpec.Backend, DaemonId and CleanupOnExit. DockerWorkflowStep.CMakeBuildDirectory builds an existing configured tree. OperationOverview.DockerCleanup carries optional DockerCleanupStatus snapshots through operations/overview. ResourceId identifies the full Engine ID or the managed Compose namespace. A null collection means no recorded cleanup intent.

EngineHttp accepts ImageBuild, ImagePull, ImageInspect, container lifecycle operations including logs and exec, and network and volume create/inspect/remove. The existing AuthorizeRemoval flag and matching inspection dependency are required for explicit removal. CleanupOnExit excludes volumes. See [HTTP build and registry restrictions](../en/workflows/docker.md#http-image-and-container-operations).

DockerBackend.ComposeWorker opts into the [Compose SDK worker](../en/workflows/docker.md#optional-official-compose-sdk-worker). Version and project config need no daemon binding. Managed service operations require a pinned daemon and cleanup on ComposeUp or ComposeJob. Unsupported choices fail admission.

The remote CLI adds docker-start and docker-cleanup on the existing OpenSSH, SSH.NET and local Host transports. C# callers use PrepareDockerAsync, Executions.StartAsync with domain process and Operations.GetOverviewAsync. The worker supports ComposeJob with service and CleanupOnExit, ComposeDown with AuthorizeRemoval, ComposeLogs and pinned build/pull. See [remote submission](../en/host/remote-cli.md#docker-submission-and-reconnect).
