# Implementation assembly API inventory

This appendix records public CLR declarations in the listed production implementation assemblies. These are not the
external .NET SDK package boundary. Use [External .NET API](public-api.md) for the Client/Contracts inventory and the
support boundary, including the distinction between SDK, CLI and Host wire contracts.

Public visibility here supports composition between repository assemblies. In particular, server sessions, stores,
serializers, runner hooks and backend contracts do not become third-party embedding/plugin contracts through this
inventory. See [architecture](../en/reference/architecture.md) for their responsibilities.

Serializer contexts below show only source declarations; generated metadata accessors are omitted.

Signatures retain parameter defaults, nullable annotations, generic constraints and base types. Referenced types are
namespace-qualified. Public and externally accessible protected members are included; internal/private types, test
projects, inherited members, implicit default constructors, record-synthesized equality/deconstruction members and
source-generator output are omitted. Primary constructors are shown on type declarations. Positional record properties
are represented by their constructor parameters. Attributes, method bodies and non-constant initializers remain in the
linked source.

Type descriptions come from the existing XML documentation. Member-level contracts, including cancellation,
acceptance, ownership and recovery, remain in the linked source. The original inventory was verified against Release assembly metadata. The Phase B1 ownership and moved
declarations were updated from source; repeat the metadata verification after building the extraction.

## Assemblies

| Assembly | Publicly accessible source types | Member entries |
| --- | ---: | ---: |
| [CMakeWorkflow.Core](#cmakeworkflowcore) | 5 | 2 |
| [CMakeWorkflow.CMake](#cmakeworkflowcmake) | 37 | 58 |
| [CMakeWorkflow.Execution.Evidence](#cmakeworkflowexecutionevidence) | 30 | 103 |
| [CMakeWorkflow.Execution.Persistence](#cmakeworkflowexecutionpersistence) | 1 | 0 |
| [CMakeWorkflow.Host](#cmakeworkflowhost) | 103 | 121 |
| [CMakeWorkflow.Profiling](#cmakeworkflowprofiling) | 28 | 37 |
| [CMakeWorkflow.History](#cmakeworkflowhistory) | 17 | 16 |
| [CMakeWorkflow.Tooling](#cmakeworkflowtooling) | 54 | 57 |
| [CMakeWorkflow.Campaigns](#cmakeworkflowcampaigns) | 14 | 47 |
| [CMakeWorkflow.Sources](#cmakeworkflowsources) | 5 | 9 |
| [CMakeWorkflow](#cmakeworkflow) | 0 | 0 |
| **Total** | **294** | **450** |

## CMakeWorkflow.Core

### Namespace `CMakeWorkflow.Core`

#### `CommandExecution`

Source: [src/CMakeWorkflow.Core/CommandExecution.cs](../../src/CMakeWorkflow.Core/CommandExecution.cs#L8)

```csharp
public static class CommandExecution
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.Core.CommandResult> RunAsync(string executable, System.Collections.Generic.IEnumerable<string> arguments, string workingDirectory, System.TimeSpan timeout, System.Collections.Generic.IReadOnlyDictionary<string, string?>? environment, System.Threading.CancellationToken cancellationToken);
    public static System.Threading.Tasks.Task<string> Sha256Async(string path, System.Threading.CancellationToken ct);
}
```

#### `CommandResult`

Source: [src/CMakeWorkflow.Core/CommandResult.cs](../../src/CMakeWorkflow.Core/CommandResult.cs#L5)

```csharp
public sealed record CommandResult(int ExitCode, string Output, bool TimedOut, int? ProcessId = null, string? Stdout = null, string? Stderr = null);
```

#### `IWorkflowOperationExecutor`

Extension boundary for node kinds handled outside the built-in CMake executor.

The runner verifies the built executable before invocation and owns DAG admission/checkpoint persistence. The extension
owns capture/process resources and must finish cleanup before its returned task completes. Do not retain the request or
borrowed execution resources for work after completion.

Source: [src/CMakeWorkflow.Core/IWorkflowOperationExecutor.cs](../../src/CMakeWorkflow.Core/IWorkflowOperationExecutor.cs#L9)

```csharp
public interface IWorkflowOperationExecutor
{
    bool Supports(string kind);
    System.Threading.Tasks.Task<CMakeWorkflow.Core.WorkflowOperationResult> ExecuteAsync(CMakeWorkflow.Core.WorkflowOperationRequest request, System.Threading.CancellationToken cancellationToken);
}
```

#### `WorkflowOperationRequest`

Admitted extension-node inputs with Host-local paths and verified executable identity.

Read-only collection interfaces are borrowed inputs, not permission to mutate underlying values. The runner owns
checkpoint/admission; the backend owns capture and child cleanup.

Source: [src/CMakeWorkflow.Core/WorkflowOperationRequest.cs](../../src/CMakeWorkflow.Core/WorkflowOperationRequest.cs#L25)

```csharp
public sealed record WorkflowOperationRequest(string Kind, string Executable, System.Collections.Generic.IReadOnlyList<string> Arguments, string WorkingDirectory, System.Collections.Generic.IReadOnlyDictionary<string, string> Environment, System.Collections.Generic.IReadOnlyDictionary<string, string> Options, string OutputDirectory, string NodeId, string? CpuSet = null, CMakeWorkflow.Contracts.Workflows.WorkflowProfilerRequirement? RequiredProfiler = null, string? CpuAffinityLauncher = null);
```

#### `WorkflowOperationResult`

Extension outcome awaiting runner integration and durable persistence.

Source: [src/CMakeWorkflow.Core/WorkflowOperationResult.cs](../../src/CMakeWorkflow.Core/WorkflowOperationResult.cs#L10)

```csharp
public sealed record WorkflowOperationResult(int ExitCode, string Status, System.Collections.Generic.IReadOnlyDictionary<string, string> Outputs, string? Message = null);
```

## CMakeWorkflow.CMake

### Namespace `CMakeWorkflow.CMake.Build`

#### `BuildContextSession`

Source: [src/CMakeWorkflow.CMake/Build/BuildContextSession.cs](../../src/CMakeWorkflow.CMake/Build/BuildContextSession.cs#L8)

```csharp
public sealed class BuildContextSession
{
    public CMakeWorkflow.CMake.Build.BuildContextSessionState Observe(CMakeWorkflow.CMake.Build.RequestedBuildContext request, CMakeWorkflow.CMake.Build.ObservedBuildContext observed, string phase);
    public CMakeWorkflow.CMake.Build.BuildContextSessionState State(CMakeWorkflow.CMake.Build.RequestedBuildContext request, CMakeWorkflow.CMake.Build.ObservedBuildContext observed);
    public void Validate(CMakeWorkflow.CMake.Build.RequestedBuildContext request, CMakeWorkflow.CMake.Build.ObservedBuildContext observed);
    public void BeginConfigure();
    public void Configured(CMakeWorkflow.CMake.Build.RequestedBuildContext request, CMakeWorkflow.CMake.Build.ObservedBuildContext observed);
    public static CMakeWorkflow.CMake.Build.RequestedBuildContext ResolutionRequest(CMakeWorkflow.CMake.Build.RequestedBuildContext request);
    public static void ValidateAdmission(CMakeWorkflow.CMake.Build.RequestedBuildContext request, CMakeWorkflow.CMake.Build.ObservedBuildContext observed);
}
```

#### `BuildTreeOwnership`

Source: [src/CMakeWorkflow.CMake/Build/BuildTreeOwnership.cs](../../src/CMakeWorkflow.CMake/Build/BuildTreeOwnership.cs#L10)

```csharp
public sealed class BuildTreeOwnership : System.IDisposable
{
    public static string CanonicalPath(string path);
    public static void RejectController(string tree, string? controller);
    public static void PropagateTo(System.Diagnostics.ProcessStartInfo info);
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.BuildTreeOwnership> AcquireAsync(System.Collections.Generic.IEnumerable<string> trees, System.Threading.CancellationToken ct);
    public void Dispose();
}
```

#### `CMakeBuildCommand`

Source: [src/CMakeWorkflow.CMake/Build/CMakeBuildCommand.cs](../../src/CMakeWorkflow.CMake/Build/CMakeBuildCommand.cs#L5)

```csharp
public sealed record CMakeBuildCommand(System.Collections.Generic.IReadOnlyList<string> Arguments, string WorkingDirectory)
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.CMakeBuildCommand> CreateAsync(CMakeWorkflow.CMake.Build.CMakeTargetRef target, System.Threading.CancellationToken ct);
}
```

#### `CMakeConfiguration`

Source: [src/CMakeWorkflow.CMake/Build/CMakeConfiguration.cs](../../src/CMakeWorkflow.CMake/Build/CMakeConfiguration.cs#L4)

```csharp
public static class CMakeConfiguration
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.CMakeTargetRef> ResolveAsync(CMakeWorkflow.CMake.Build.CMakeTargetRef target, System.Threading.CancellationToken ct);
}
```

#### `CMakeFileApi`

Source: [src/CMakeWorkflow.CMake/Build/CMakeFileApi.cs](../../src/CMakeWorkflow.CMake/Build/CMakeFileApi.cs#L3)

```csharp
public static class CMakeFileApi
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.BuiltArtifact> ResolveExecutableAsync(CMakeWorkflow.CMake.Build.CMakeTargetRef target, System.Threading.CancellationToken ct, System.Action<string>? readGuard = null);
}
```

#### `CMakeInspection`

Source: [src/CMakeWorkflow.CMake/Build/CMakeInspection.cs](../../src/CMakeWorkflow.CMake/Build/CMakeInspection.cs#L7)

```csharp
public static class CMakeInspection
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.ObservedBuildContext> InspectAsync(string buildDirectory, System.Threading.CancellationToken ct, System.Action<string>? readGuard = null);
    public static void ValidateIdentity(CMakeWorkflow.CMake.Build.RequestedBuildContext request, CMakeWorkflow.CMake.Build.ObservedBuildContext observed);
    public static CMakeWorkflow.CMake.Build.CMakeTargetRef Resolve(CMakeWorkflow.CMake.Build.RequestedBuildContext request, CMakeWorkflow.CMake.Build.ObservedBuildContext observed, string target = "");
    public static CMakeWorkflow.CMake.Build.NativeTargetObservation RequireTarget(CMakeWorkflow.CMake.Build.ObservedBuildContext observed, CMakeWorkflow.CMake.Build.CMakeTargetRef target, bool executableOnly = false);
}
```

#### `ExternalCMakeBuildContext`

Source: [src/CMakeWorkflow.CMake/Build/ExternalCMakeBuildContext.cs](../../src/CMakeWorkflow.CMake/Build/ExternalCMakeBuildContext.cs#L4)

```csharp
public sealed class ExternalCMakeBuildContext : CMakeWorkflow.CMake.Build.ICMakeBuildContext
{
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.BuiltArtifact> EnsureBuiltAsync(CMakeWorkflow.CMake.Build.CMakeTargetRef target, System.Threading.CancellationToken cancellationToken);
}
```

#### `ICMakeBuildContext`

Source: [src/CMakeWorkflow.CMake/Build/ICMakeBuildContext.cs](../../src/CMakeWorkflow.CMake/Build/ICMakeBuildContext.cs#L4)

```csharp
public interface ICMakeBuildContext
{
    System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.BuiltArtifact> EnsureBuiltAsync(CMakeWorkflow.CMake.Build.CMakeTargetRef target, System.Threading.CancellationToken cancellationToken);
}
```

#### `PreparedCMakeBuildContext`

Source: [src/CMakeWorkflow.CMake/Build/PreparedCMakeBuildContext.cs](../../src/CMakeWorkflow.CMake/Build/PreparedCMakeBuildContext.cs#L5)

```csharp
public sealed class PreparedCMakeBuildContext : CMakeWorkflow.CMake.Build.ICMakeBuildContext
{
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.BuiltArtifact> EnsureBuiltAsync(CMakeWorkflow.CMake.Build.CMakeTargetRef target, System.Threading.CancellationToken cancellationToken);
}
```

### Namespace `CMakeWorkflow.CMake.Execution`

#### `ProcessRunner`

Source: [src/CMakeWorkflow.CMake/Execution/ProcessRunner.cs](../../src/CMakeWorkflow.CMake/Execution/ProcessRunner.cs#L8)

```csharp
public static class ProcessRunner
{
    public static System.Threading.Tasks.Task RunAsync(string file, System.Collections.Generic.IReadOnlyList<string> args, string workingDirectory, System.Threading.CancellationToken ct);
}
```

#### `WorkflowCommandDispatcher`

Journal-backed adapter for an ordered series of external commands. This is not a second DAG planner: the caller owns its
domain-specific step order; the regular WorkflowProcessDispatcher owns all child-process execution/cleanup.

Source: [src/CMakeWorkflow.CMake/Execution/WorkflowCommandDispatcher.cs](../../src/CMakeWorkflow.CMake/Execution/WorkflowCommandDispatcher.cs#L14)

```csharp
public sealed class WorkflowCommandDispatcher
{
    public WorkflowCommandDispatcher(string output, System.Text.Json.Nodes.JsonArray commands, bool resume, System.Collections.Generic.IReadOnlyDictionary<string, string> environment, System.Action<CMakeWorkflow.CMake.Execution.WorkflowDispatchEvent>? observer = null);
    public System.Threading.Tasks.Task<string> RunAsync(string label, string executable, System.Collections.Generic.IEnumerable<string> arguments, string? declaredOutput, int timeoutSeconds, System.Threading.CancellationToken ct);
}
```

#### `WorkflowDispatchEvent`

Source: [src/CMakeWorkflow.CMake/Execution/WorkflowDispatchEvent.cs](../../src/CMakeWorkflow.CMake/Execution/WorkflowDispatchEvent.cs#L3)

```csharp
public sealed record WorkflowDispatchEvent(string Type, string Label, System.TimeSpan Elapsed);
```

#### `WorkflowProcessDispatcher`

Source: [src/CMakeWorkflow.CMake/Execution/WorkflowProcessDispatcher.cs](../../src/CMakeWorkflow.CMake/Execution/WorkflowProcessDispatcher.cs#L7)

```csharp
public static class WorkflowProcessDispatcher
{
    public static System.Threading.Tasks.Task<int> RunAsync(CMakeWorkflow.CMake.Reporting.NodeResult result, System.Collections.Generic.IReadOnlyDictionary<string, string> environment, string output, System.Threading.CancellationToken ct, System.Action<System.TimeSpan>? heartbeat = null);
}
```

#### `WorkflowRunner`

Owns a CMake run lease, DAG scheduling and durable run checkpoints.

The Host/CLI caller owns outer operation admission and finalization; this runner owns run-file persistence and domain
execution resources. Events are audit/progress evidence, not recovery authority. Interrupted running intents are
quarantined as outcome_unknown rather than automatically re-executed.

Source: [src/CMakeWorkflow.CMake/Execution/WorkflowRunner.cs](../../src/CMakeWorkflow.CMake/Execution/WorkflowRunner.cs#L19)

```csharp
public static class WorkflowRunner
{
    public static System.Threading.Tasks.Task<int> RunAsync(CMakeWorkflow.CMake.Planning.WorkflowPlan plan, int jobs, string output, System.Threading.CancellationToken ct, CMakeWorkflow.Core.IWorkflowOperationExecutor? extension = null, bool eventsToStdout = false, bool resume = false, System.Func<string, System.Threading.CancellationToken, System.Threading.Tasks.Task>? beforeExternalDispatch = null, System.Collections.Generic.IReadOnlyDictionary<string, CMakeWorkflow.CMake.Toolchains.WorkflowToolchainRuntime>? toolchains = null, string? sourceSnapshotId = null);
}
```

### Namespace `CMakeWorkflow.CMake.Planning`

#### `PlanDiagnostic`

Source: [src/CMakeWorkflow.CMake/Planning/PlanDiagnostic.cs](../../src/CMakeWorkflow.CMake/Planning/PlanDiagnostic.cs#L3)

```csharp
public sealed record PlanDiagnostic(string Severity, string Message);
```

#### `PlannedNode`

Source: [src/CMakeWorkflow.CMake/Planning/PlannedNode.cs](../../src/CMakeWorkflow.CMake/Planning/PlannedNode.cs#L6)

```csharp
public sealed record PlannedNode(CMakeWorkflow.Contracts.Workflows.WorkflowNode Definition, CMakeWorkflow.CMake.Build.CMakeTargetRef Target, string WorkingDirectory, System.Collections.Generic.IReadOnlyList<string> Dependencies, CMakeWorkflow.CMake.Build.RequestedBuildContext Requested, CMakeWorkflow.CMake.Build.ObservedBuildContext Observed, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.CMake.Planning.PlanDiagnostic> Diagnostics, CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding? Toolchain = null)
{
    public string? CompilerCacheProfile { get; init; }
}
```

#### `WorkflowPlan`

Source: [src/CMakeWorkflow.CMake/Planning/WorkflowPlan.cs](../../src/CMakeWorkflow.CMake/Planning/WorkflowPlan.cs#L3)

```csharp
public sealed record WorkflowPlan(string File, string ManifestHash, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.CMake.Planning.PlannedNode> Nodes);
```

#### `WorkflowPlanNodeView`

Source: [src/CMakeWorkflow.CMake/Planning/WorkflowPlanNodeView.cs](../../src/CMakeWorkflow.CMake/Planning/WorkflowPlanNodeView.cs#L5)

```csharp
public sealed record WorkflowPlanNodeView(string Id, string Kind, string Target, string BuildDirectory, string? Configuration, System.Collections.Generic.List<string> Dependencies, string ObservedState, System.Collections.Generic.List<CMakeWorkflow.CMake.Planning.PlanDiagnostic> Diagnostics, System.Collections.Generic.List<string> Resources, bool Exclusive, System.Collections.Generic.List<CMakeWorkflow.Contracts.Workflows.WorkflowArtifactInput> Inputs, System.Collections.Generic.List<CMakeWorkflow.Contracts.Workflows.WorkflowArtifactOutput> Outputs, CMakeWorkflow.Contracts.Workflows.WorkflowExecutionConstraints? Constraints);
```

#### `WorkflowPlanView`

Source: [src/CMakeWorkflow.CMake/Planning/WorkflowPlanView.cs](../../src/CMakeWorkflow.CMake/Planning/WorkflowPlanView.cs#L3)

```csharp
public sealed record WorkflowPlanView(int SchemaVersion, string Workflow, string ManifestHash, bool Valid, System.Collections.Generic.List<CMakeWorkflow.CMake.Planning.WorkflowPlanNodeView> Nodes);
```

#### `WorkflowPlanner`

Source: [src/CMakeWorkflow.CMake/Planning/WorkflowPlanner.cs](../../src/CMakeWorkflow.CMake/Planning/WorkflowPlanner.cs#L9)

```csharp
public static class WorkflowPlanner
{
    public static System.StringComparer PathComparer { get; }
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Planning.WorkflowPlan> LoadAsync(string file, System.Collections.Generic.IReadOnlyList<string> only, string? controllerDirectory, System.Threading.CancellationToken ct, System.Action<string>? readGuard = null);
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Planning.WorkflowPlan> LoadSnapshotAsync(string originalManifestPath, byte[] snapshot, System.Collections.Generic.IReadOnlyList<string> only, string? controllerDirectory, System.Threading.CancellationToken ct, System.Action<string>? readGuard = null);
}
```

### Namespace `CMakeWorkflow.CMake.Recipes`

#### `BenchmarkMatrixWorkflowBuilder`

Validates Cartesian expansion limits and creates builds followed by serialized timing nodes.

Pure in-memory graph construction: no filesystem access, build, target execution or profiler launch. The caller owns
manifest persistence, Host path authorization, planning and durable admission. At execution time, builds/configuration
can mutate native trees and run/profile/test commands can have external effects. Recovery must use verified checkpoints
and must not replay uncertain running nodes blindly.

Source: [src/CMakeWorkflow.CMake/Recipes/BenchmarkMatrixWorkflowBuilder.cs](../../src/CMakeWorkflow.CMake/Recipes/BenchmarkMatrixWorkflowBuilder.cs#L13)

```csharp
public static class BenchmarkMatrixWorkflowBuilder
{
    public const int MaxNodes = 4096;
    public static CMakeWorkflow.Contracts.Workflows.WorkflowDocument Build(CMakeWorkflow.Contracts.Recipes.BenchmarkMatrixRecipeV1 recipe);
}
```

#### `BenchmarkWorkflowBuilder`

Validates a benchmark recipe and creates a build followed by serial timing dependencies.

Pure in-memory graph construction: no filesystem access, build, target execution or profiler launch. The caller owns
manifest persistence, Host path authorization, planning and durable admission. At execution time, builds/configuration
can mutate native trees and run/profile/test commands can have external effects. Recovery must use verified checkpoints
and must not replay uncertain running nodes blindly.

Source: [src/CMakeWorkflow.CMake/Recipes/BenchmarkWorkflowBuilder.cs](../../src/CMakeWorkflow.CMake/Recipes/BenchmarkWorkflowBuilder.cs#L14)

```csharp
public static class BenchmarkWorkflowBuilder
{
    public static CMakeWorkflow.Contracts.Workflows.WorkflowDocument Build(CMakeWorkflow.Contracts.Recipes.BenchmarkRecipeV1 recipe);
}
```

#### `BuildMatrixWorkflowBuilder`

Validates matrix limits and creates every variant/target build node.

Pure in-memory graph construction: no filesystem access, build, target execution or profiler launch. The caller owns
manifest persistence, Host path authorization, planning and durable admission. At execution time, builds/configuration
can mutate native trees and run/profile/test commands can have external effects. Recovery must use verified checkpoints
and must not replay uncertain running nodes blindly.

Source: [src/CMakeWorkflow.CMake/Recipes/BuildMatrixWorkflowBuilder.cs](../../src/CMakeWorkflow.CMake/Recipes/BuildMatrixWorkflowBuilder.cs#L13)

```csharp
public static class BuildMatrixWorkflowBuilder
{
    public const int MaxNodes = 512;
    public static CMakeWorkflow.Contracts.Workflows.WorkflowDocument Build(CMakeWorkflow.Contracts.Recipes.BuildMatrixRecipeV1 recipe);
}
```

#### `TargetWorkflowBuilder`

Source: [src/CMakeWorkflow.CMake/Recipes/TargetWorkflowBuilder.cs](../../src/CMakeWorkflow.CMake/Recipes/TargetWorkflowBuilder.cs#L6)

```csharp
public static class TargetWorkflowBuilder
{
    public static CMakeWorkflow.Contracts.Workflows.WorkflowDocument Build(string action, string buildDirectory, string? target, string? secondTarget, string? configuration, System.Collections.Generic.IReadOnlyList<string>? arguments, System.Collections.Generic.IReadOnlyList<string>? secondArguments, CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding? toolchain = null);
}
```

#### `TestMatrixWorkflowBuilder`

Validates CTest filters and creates one build with parallel or chained test groups.

Pure in-memory graph construction: no filesystem access, build, target execution or profiler launch. The caller owns
manifest persistence, Host path authorization, planning and durable admission. At execution time, builds/configuration
can mutate native trees and run/profile/test commands can have external effects. Recovery must use verified checkpoints
and must not replay uncertain running nodes blindly.

Source: [src/CMakeWorkflow.CMake/Recipes/TestMatrixWorkflowBuilder.cs](../../src/CMakeWorkflow.CMake/Recipes/TestMatrixWorkflowBuilder.cs#L14)

```csharp
public static class TestMatrixWorkflowBuilder
{
    public const int MaxGroups = 64;
    public static CMakeWorkflow.Contracts.Workflows.WorkflowDocument Build(CMakeWorkflow.Contracts.Recipes.TestMatrixRecipeV1 recipe);
}
```

#### `TwoTargetWorkflow`

Minimal interleaved-build probe, NOT a general workflow scheduler. A single external context owns both build operations
and preserves their order.

Source: [src/CMakeWorkflow.CMake/Recipes/TwoTargetWorkflow.cs](../../src/CMakeWorkflow.CMake/Recipes/TwoTargetWorkflow.cs#L10)

```csharp
public static class TwoTargetWorkflow
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct);
}
```

### Namespace `CMakeWorkflow.CMake.Reporting`

#### `WorkflowQueries`

Source: [src/CMakeWorkflow.CMake/Reporting/WorkflowQueries.cs](../../src/CMakeWorkflow.CMake/Reporting/WorkflowQueries.cs#L10)

```csharp
public static class WorkflowQueries
{
    public static CMakeWorkflow.CMake.Planning.WorkflowPlanView PlanView(CMakeWorkflow.CMake.Planning.WorkflowPlan plan);
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Reporting.WorkflowReportSnapshot> ReportAsync(string directory, System.Threading.CancellationToken ct, System.Action<string>? readGuard = null);
    public static CMakeWorkflow.CMake.Reporting.WorkflowReportSnapshot ReportFromBytes(string directory, byte[] bytes);
    public static System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.TargetResolutionView> ResolveAsync(string buildDirectory, string target, string? configuration, System.Threading.CancellationToken ct, System.Action<string>? readGuard = null);
}
```

### Namespace `CMakeWorkflow.CMake.Serialization`

#### `WorkflowManifestBytes`

Source: [src/CMakeWorkflow.CMake/Serialization/WorkflowManifestBytes.cs](../../src/CMakeWorkflow.CMake/Serialization/WorkflowManifestBytes.cs#L7)

```csharp
public static class WorkflowManifestBytes
{
    public static byte[] Serialize(CMakeWorkflow.Contracts.Workflows.WorkflowDocument document);
    public static System.Threading.Tasks.Task WriteNewAsync(string output, CMakeWorkflow.Contracts.Workflows.WorkflowDocument document, System.Threading.CancellationToken ct);
}
```

#### `WorkflowProtocolJson`

Source: [src/CMakeWorkflow.CMake/Serialization/WorkflowProtocolJson.cs](../../src/CMakeWorkflow.CMake/Serialization/WorkflowProtocolJson.cs#L8)

```csharp
public class WorkflowProtocolJson : System.Text.Json.Serialization.JsonSerializerContext
{
}
```

### Namespace `CMakeWorkflow.CMake.Toolchains`

#### `IWorkflowToolchainProvider`

Source: [src/CMakeWorkflow.CMake/Toolchains/IWorkflowToolchainProvider.cs](../../src/CMakeWorkflow.CMake/Toolchains/IWorkflowToolchainProvider.cs#L7)

```csharp
public interface IWorkflowToolchainProvider
{
    System.Threading.Tasks.Task<CMakeWorkflow.CMake.Toolchains.WorkflowToolchainRuntime> ResolveAsync(CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding binding, System.Threading.CancellationToken ct);
}
```

#### `MissingWorkflowToolException`

Source: [src/CMakeWorkflow.CMake/Toolchains/MissingWorkflowToolException.cs](../../src/CMakeWorkflow.CMake/Toolchains/MissingWorkflowToolException.cs#L9)

```csharp
public sealed class MissingWorkflowToolException(string executable, System.Exception inner) : System.IO.IOException
{
    public string Executable { get; }
}
```

#### `LinuxCompilerConfiguration`

Source: [src/CMakeWorkflow.CMake/Toolchains/LinuxCompilerConfiguration.cs](../../src/CMakeWorkflow.CMake/Toolchains/LinuxCompilerConfiguration.cs)

```csharp
public sealed record LinuxCompilerConfiguration(string Sysroot, string TargetTriple, string Linker, string Archiver, string Ranlib, string DriverFlags);
```

#### `WorkflowVcpkgConfiguration`

Source: [src/CMakeWorkflow.CMake/Toolchains/WorkflowVcpkgConfiguration.cs](../../src/CMakeWorkflow.CMake/Toolchains/WorkflowVcpkgConfiguration.cs)

```csharp
public sealed record WorkflowVcpkgConfiguration(string ManifestRoot, string InstalledDirectory, string VcpkgToolchain, string ChainloadToolchain, string Triplet);
```

#### `WorkflowToolchainAdmission`

Source: [src/CMakeWorkflow.CMake/Toolchains/WorkflowToolchainAdmission.cs](../../src/CMakeWorkflow.CMake/Toolchains/WorkflowToolchainAdmission.cs#L9)

```csharp
public static class WorkflowToolchainAdmission
{
    public static System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyDictionary<string, CMakeWorkflow.CMake.Toolchains.WorkflowToolchainRuntime>> ResolveAsync(CMakeWorkflow.CMake.Planning.WorkflowPlan plan, CMakeWorkflow.CMake.Toolchains.IWorkflowToolchainProvider? provider, System.Threading.CancellationToken ct);
    public static System.Collections.Generic.List<CMakeWorkflow.CMake.Toolchains.WorkflowToolchainIdentity> Identities(System.Collections.Generic.IReadOnlyDictionary<string, CMakeWorkflow.CMake.Toolchains.WorkflowToolchainRuntime> selected);
    public static void RequireSameIdentity(System.Collections.Generic.IReadOnlyList<CMakeWorkflow.CMake.Toolchains.WorkflowToolchainIdentity> recorded, System.Collections.Generic.IReadOnlyDictionary<string, CMakeWorkflow.CMake.Toolchains.WorkflowToolchainRuntime> selected);
    public static void ValidateBuildTree(string buildDirectory, CMakeWorkflow.CMake.Toolchains.WorkflowToolchainRuntime? selected);
}
```

#### `WorkflowToolchainRuntime`

Source: [src/CMakeWorkflow.CMake/Toolchains/WorkflowToolchainRuntime.cs](../../src/CMakeWorkflow.CMake/Toolchains/WorkflowToolchainRuntime.cs#L6)

```csharp
public sealed record WorkflowToolchainRuntime(string CMake, string? Ninja, string Compiler, string? Sdk, string? EnvironmentProfileId, string Generator, string Fingerprint, System.Collections.Generic.IReadOnlyDictionary<string, string> Variables)
{
    public CMakeWorkflow.CMake.Toolchains.WorkflowVcpkgConfiguration? Vcpkg { get; init; }
    public CMakeWorkflow.CMake.Toolchains.LinuxCompilerConfiguration? LinuxCompiler { get; init; }
    public CMakeWorkflow.CMake.Toolchains.LinuxToolchainIdentity? Linux { get; init; }
    public string? CCompiler { get; init; }
    public string? CTest { get; init; }
    public bool RequireConfiguredFingerprint { get; init; }
}
```

### Namespace `CMakeWorkflow.CMake`

#### `WorkflowCommand`

Source: [src/CMakeWorkflow.CMake/WorkflowCommand.cs](../../src/CMakeWorkflow.CMake/WorkflowCommand.cs#L10)

```csharp
public static class WorkflowCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string command, string[] args, System.Threading.CancellationToken ct, CMakeWorkflow.Core.IWorkflowOperationExecutor? extension = null, System.Action<string>? onRunDirectory = null, CMakeWorkflow.CMake.Toolchains.IWorkflowToolchainProvider? toolchainProvider = null);
}
```

#### `WorkflowReconcileCommand`

Source: [src/CMakeWorkflow.CMake/WorkflowReconcileCommand.cs](../../src/CMakeWorkflow.CMake/WorkflowReconcileCommand.cs#L10)

```csharp
public static class WorkflowReconcileCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct);
}
```

## CMakeWorkflow.Execution.Evidence

### Namespace `CMakeWorkflow.CMake.Artifacts`

#### `ArtifactReference`

Source: [src/CMakeWorkflow.Execution.Evidence/Artifacts/ArtifactReference.cs](../../src/CMakeWorkflow.Execution.Evidence/Artifacts/ArtifactReference.cs#L5)

```csharp
public sealed record ArtifactReference(string BuildNode, CMakeWorkflow.CMake.Build.CMakeTargetRef Target, string Executable, string Sha256, string Materialization);
```

#### `WorkflowArtifactEvidence`

Source: [src/CMakeWorkflow.Execution.Evidence/Artifacts/WorkflowArtifactEvidence.cs](../../src/CMakeWorkflow.Execution.Evidence/Artifacts/WorkflowArtifactEvidence.cs#L3)

```csharp
public sealed record WorkflowArtifactEvidence(string Name, string Path, string Sha256, string Role, string? From = null, string? SnapshotPath = null);
```

#### `WorkflowArtifactView`

Source: [src/CMakeWorkflow.Execution.Evidence/Artifacts/WorkflowArtifactView.cs](../../src/CMakeWorkflow.Execution.Evidence/Artifacts/WorkflowArtifactView.cs#L3)

```csharp
public sealed record WorkflowArtifactView(string Type, string Path, string? Sha256);
```

### Namespace `CMakeWorkflow.CMake.Build`

#### `BuildContextSessionState`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/BuildContextSessionState.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/BuildContextSessionState.cs#L3)

```csharp
public sealed record BuildContextSessionState(string Mode, string Policy, string Provenance, CMakeWorkflow.CMake.Build.GenerationObservation Generation, string GenerationChange, bool ObservedPropertiesChanged, bool RequiresConfigure);
```

#### `BuiltArtifact`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/BuiltArtifact.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/BuiltArtifact.cs#L3)

```csharp
public sealed record BuiltArtifact(CMakeWorkflow.CMake.Build.CMakeTargetRef TargetRef, string ExecutablePath);
```

#### `CMakeTargetRef`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/CMakeTargetRef.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/CMakeTargetRef.cs#L3)

```csharp
public sealed record CMakeTargetRef(string BuildDirectory, string Target, string? Configuration);
```

#### `ConfigureProvenance`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/ConfigureProvenance.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/ConfigureProvenance.cs#L3)

```csharp
public sealed class ConfigureProvenance
{
    public string State { get; set; }
    public System.DateTimeOffset At { get; set; }
    public string BuildDirectory { get; set; }
    public string SourceDirectory { get; set; }
    public string? Preset { get; set; }
    public string? IndexFile { get; set; }
    public string? IndexHash { get; set; }
    public int? ExitCode { get; set; }
    public string? Executable { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? BuildVariantId { get; set; }
    public System.Collections.Generic.List<string> Arguments { get; set; }
}
```

#### `GenerationObservation`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/GenerationObservation.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/GenerationObservation.cs#L4)

```csharp
public sealed record GenerationObservation(string? IndexFile, string? IndexHash)
{
    public static CMakeWorkflow.CMake.Build.GenerationObservation From(CMakeWorkflow.CMake.Build.ObservedBuildContext context);
    public bool Known { get; }
}
```

#### `NativeBuildResult`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/NativeBuildResult.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/NativeBuildResult.cs#L3)

```csharp
public sealed record NativeBuildResult(CMakeWorkflow.CMake.Build.CMakeTargetRef Target, string Verification, int? BackendExitCode, string? ObservationIndex, CMakeWorkflow.CMake.Build.GenerationObservation? Generation = null);
```

#### `NativeTargetObservation`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/NativeTargetObservation.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/NativeTargetObservation.cs#L3)

```csharp
public sealed record NativeTargetObservation(string Name, string Configuration, string Type, string? Executable, string Evidence);
```

#### `ObservedBuildContext`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/ObservedBuildContext.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/ObservedBuildContext.cs#L3)

```csharp
public sealed class ObservedBuildContext
{
    public string BuildDirectory { get; set; }
    public string State { get; set; }
    public string Freshness { get; set; }
    public string PresetState { get; set; }
    public string? SourceDirectory { get; set; }
    public string? Generator { get; set; }
    public bool? MultiConfig { get; set; }
    public System.Collections.Generic.List<string> Configurations { get; set; }
    public string? IndexFile { get; set; }
    public string? IndexHash { get; set; }
    public string? CMakeExecutable { get; set; }
    public string? CTestExecutable { get; set; }
    public bool HasCodeModel { get; set; }
    public bool HasCacheReply { get; set; }
    public System.Collections.Generic.List<string> Toolchains { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.CMake.Build.NativeTargetObservation> Targets { get; set; }
    public System.Collections.Generic.List<string> Diagnostics { get; set; }
    public CMakeWorkflow.CMake.Build.ConfigureProvenance? ManagedConfigure { get; set; }
}
```

#### `RequestedBuildContext`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/RequestedBuildContext.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/RequestedBuildContext.cs#L3)

```csharp
public sealed record RequestedBuildContext(string BuildDirectory, string? Configuration = null, string? ConfigurePreset = null, string? SourceDirectory = null, string ProvenancePolicy = "strict", string Mode = "legacy", string? Generator = null);
```

#### `TargetResolutionView`

Source: [src/CMakeWorkflow.Execution.Evidence/Build/TargetResolutionView.cs](../../src/CMakeWorkflow.Execution.Evidence/Build/TargetResolutionView.cs#L3)

```csharp
public sealed record TargetResolutionView(int SchemaVersion, string BuildDirectory, string Target, string? Configuration, string Executable);
```

### Namespace `CMakeWorkflow.CMake.Recovery`

#### `WorkflowEvent`

Source: [src/CMakeWorkflow.Execution.Evidence/Recovery/WorkflowEvent.cs](../../src/CMakeWorkflow.Execution.Evidence/Recovery/WorkflowEvent.cs#L4)

```csharp
public sealed record WorkflowEvent(int SchemaVersion, long Sequence, System.DateTimeOffset Timestamp, string Type, string RunDirectory, string? NodeId, string? NodeKind, string? Status, int? ExitCode, string? Error, System.Collections.Generic.List<CMakeWorkflow.CMake.Artifacts.WorkflowArtifactView> Artifacts);
```

#### `WorkflowReconciliation`

Source: [src/CMakeWorkflow.Execution.Evidence/Recovery/WorkflowReconciliation.cs](../../src/CMakeWorkflow.Execution.Evidence/Recovery/WorkflowReconciliation.cs#L5)

```csharp
public sealed record WorkflowReconciliation(string Id, System.DateTimeOffset Timestamp, string Actor, string Host, string? NodeId, string Decision, string Reason, string CheckpointSha256, string PreviousRunStatus, string? PreviousRecoveryPhase, CMakeWorkflow.CMake.Reporting.NodeResult? PreviousNode, bool ProcessesConfirmedStopped);
```

### Namespace `CMakeWorkflow.CMake.Reporting`

#### `BenchmarkMetricSample`

Source: [src/CMakeWorkflow.Execution.Evidence/Reporting/BenchmarkMetricSample.cs](../../src/CMakeWorkflow.Execution.Evidence/Reporting/BenchmarkMetricSample.cs)

```csharp
public sealed record BenchmarkMetricSample(string Name, string Unit, string Direction, string Path, double Value);
```

#### `CompilerCacheStatistics`

Source: [src/CMakeWorkflow.Execution.Evidence/Reporting/CompilerCacheStatistics.cs](../../src/CMakeWorkflow.Execution.Evidence/Reporting/CompilerCacheStatistics.cs#L5)

```csharp
public sealed record CompilerCacheStatistics(int SchemaVersion, string Profile, string Provider, string Scope,
    long? Hits = null, long? Misses = null, long? RemoteReadHits = null, long? RemoteWrites = null,
    double? CompilerWorkSeconds = null, long? BytesRead = null, long? BytesWritten = null,
    double? CompileSeconds = null);
```

#### `NativeExecutionReport`

Source: [src/CMakeWorkflow.Execution.Evidence/Reporting/NativeExecutionReport.cs](../../src/CMakeWorkflow.Execution.Evidence/Reporting/NativeExecutionReport.cs)

```csharp
public sealed record NativeExecutionReport(string WorkspaceId, string OperationId, string RequestDigest, string WorkflowDocumentId, string PlanDocumentId, string DispatchIdentity, string RunDirectory, int ExitCode, CMakeWorkflow.CMake.Reporting.WorkflowReport Report, System.DateTimeOffset? OperatorCancellationRequestedAt = null);
```

#### `NodeResult`

Source: [src/CMakeWorkflow.Execution.Evidence/Reporting/NodeResult.cs](../../src/CMakeWorkflow.Execution.Evidence/Reporting/NodeResult.cs#L5)

```csharp
public sealed class NodeResult
{
    public string Id { get; set; }
    public string Kind { get; set; }
    public CMakeWorkflow.Contracts.Workflows.BenchmarkTrial? BenchmarkTrial { get; init; }
    public System.Collections.Generic.List<string> Dependencies { get; set; }
    public string BuildDirectory { get; set; }
    public string? Configuration { get; set; }
    public string Target { get; set; }
    public string Status { get; set; }
    public System.DateTimeOffset? StartedAt { get; set; }
    public System.DateTimeOffset? FinishedAt { get; set; }
    public double? DurationSeconds { get; set; }
    public double? ProcessDurationSeconds { get; set; }
    public System.Collections.Generic.IReadOnlyList<CMakeWorkflow.CMake.Reporting.BenchmarkMetricSample>? Metrics { get; set; }
    public CMakeWorkflow.Contracts.Workflows.ProcessResourceUsage? ProcessResources { get; set; }
    public int? ExitCode { get; set; }
    public string? Executable { get; set; }
    public string? ExecutableSha256 { get; set; }
    public System.Collections.Generic.List<string> Arguments { get; set; }
    public string? EnvironmentOverrideHash { get; set; }
    public string? ToolchainFingerprint { get; set; }
    public string? BuildVariantId { get; set; }
    public string? KitLockSha256 { get; set; }
    public string? CompilerCacheFingerprint { get; set; }
    public CMakeWorkflow.CMake.Reporting.CompilerCacheStatistics? CompilerCache { get; set; }
    public string? ActionDigest { get; set; }
    public bool? ActionCacheHit { get; set; }
    public string WorkingDirectory { get; set; }
    public string? Stdout { get; set; }
    public string? Stderr { get; set; }
    public string? Error { get; set; }
    public CMakeWorkflow.CMake.Build.RequestedBuildContext? RequestedContext { get; set; }
    public CMakeWorkflow.CMake.Build.ObservedBuildContext? ObservedContext { get; set; }
    public CMakeWorkflow.CMake.Build.ObservedBuildContext? ObservationAfter { get; set; }
    public CMakeWorkflow.CMake.Build.NativeBuildResult? BuildVerification { get; set; }
    public CMakeWorkflow.CMake.Artifacts.ArtifactReference? Artifact { get; set; }
    public CMakeWorkflow.CMake.Build.ConfigureProvenance? Configure { get; set; }
    public CMakeWorkflow.CMake.Build.BuildContextSessionState? SessionBefore { get; set; }
    public CMakeWorkflow.CMake.Build.BuildContextSessionState? SessionAfter { get; set; }
    public string ExperimentResult { get; set; }
    public System.Collections.Generic.Dictionary<string, string> Outputs { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.CMake.Artifacts.WorkflowArtifactEvidence> DeclaredArtifacts { get; set; }
    public System.Collections.Generic.Dictionary<string, string> ExecutionConditions { get; set; }
    public CMakeWorkflow.Core.WorkflowProfileEvidence? Profile { get; set; }
}
```

#### `WorkflowFinding`

Source: [src/CMakeWorkflow.Execution.Evidence/Reporting/WorkflowFinding.cs](../../src/CMakeWorkflow.Execution.Evidence/Reporting/WorkflowFinding.cs#L3)

```csharp
public sealed record WorkflowFinding(string Code, string Severity, string NodeId, string Message, string[] SuggestedProfiles);
```

#### `WorkflowReport`

Source: [src/CMakeWorkflow.Execution.Evidence/Reporting/WorkflowReport.cs](../../src/CMakeWorkflow.Execution.Evidence/Reporting/WorkflowReport.cs#L6)

```csharp
public sealed class WorkflowReport
{
    public int SchemaVersion { get; set; }
    public string Workflow { get; set; }
    public string ManifestHash { get; set; }
    public string? SourceSnapshotId { get; set; }
    public System.DateTimeOffset StartedAt { get; set; }
    public System.DateTimeOffset? FinishedAt { get; set; }
    public string Status { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.CMake.Reporting.NodeResult> Nodes { get; set; }
    public string? Error { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.CMake.Reporting.WorkflowFinding> Findings { get; set; }
    public int ResumeCount { get; set; }
    public string? RecoveryPhase { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.CMake.Recovery.WorkflowReconciliation> Reconciliations { get; set; }
    public CMakeWorkflow.CMake.Toolchains.HostEnvironment? Environment { get; set; }
    public CMakeWorkflow.CMake.Toolchains.HostEnvironment? EnvironmentAtEnd { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.CMake.Toolchains.BuildEnvironment> BuildEnvironments { get; set; }
    public System.Collections.Generic.List<CMakeWorkflow.CMake.Toolchains.WorkflowToolchainIdentity> Toolchains { get; set; }
}
```

#### `WorkflowReportSnapshot`

Source: [src/CMakeWorkflow.Execution.Evidence/Reporting/WorkflowReportSnapshot.cs](../../src/CMakeWorkflow.Execution.Evidence/Reporting/WorkflowReportSnapshot.cs#L3)

```csharp
public sealed record WorkflowReportSnapshot(int SchemaVersion, string RunDirectory, string Revision, CMakeWorkflow.CMake.Reporting.WorkflowReport Report);
```

### Namespace `CMakeWorkflow.CMake.Toolchains`

#### `BuildEnvironment`

Source: [src/CMakeWorkflow.Execution.Evidence/Toolchains/BuildEnvironment.cs](../../src/CMakeWorkflow.Execution.Evidence/Toolchains/BuildEnvironment.cs#L5)

```csharp
public sealed record BuildEnvironment(string Directory, string? Configuration, string? Generator, string? Compiler, string? CompilerId, string? CompilerVersion, string? Flags, string Fingerprint);
```

#### `HostEnvironment`

Source: [src/CMakeWorkflow.Execution.Evidence/Toolchains/HostEnvironment.cs](../../src/CMakeWorkflow.Execution.Evidence/Toolchains/HostEnvironment.cs#L5)

```csharp
public sealed record HostEnvironment(string? HostId, string? CpuModel, string Architecture, int LogicalProcessors, int AvailableProcessors, int? PhysicalPackages, int? PhysicalCores, string OperatingSystem, string KernelVersion, string? Affinity, string? Governor, string Fingerprint);
```

#### `LinuxToolchainIdentity`

Source: [src/CMakeWorkflow.Execution.Evidence/Toolchains/LinuxToolchainIdentity.cs](../../src/CMakeWorkflow.Execution.Evidence/Toolchains/LinuxToolchainIdentity.cs)

```csharp
public sealed record LinuxToolchainIdentity(CMakeWorkflow.CMake.Toolchains.WorkflowToolSelection CMake, CMakeWorkflow.CMake.Toolchains.WorkflowToolSelection CTest, CMakeWorkflow.CMake.Toolchains.WorkflowToolSelection Ninja, string CCompiler, string CCompilerSha256, string CxxCompilerSha256, string TargetTriple)
{
    public string? CompilerVersion { get; init; }
    public string? CompilerArtifactSha256 { get; init; }
    public CMakeWorkflow.CMake.Toolchains.WorkflowToolSelection? Linker { get; init; }
    public string? SdkArtifactSha256 { get; init; }
    public string? Runtime { get; init; }
    public string? EnvironmentLockSha256 { get; init; }
    public string? VcpkgProjectSha256 { get; init; }
    public string? VcpkgPackageTreeSha256 { get; init; }
    public string? VcpkgDownloadTreeSha256 { get; init; }
}
```

#### `WorkflowToolSelection`

Source: [src/CMakeWorkflow.Execution.Evidence/Toolchains/WorkflowToolSelection.cs](../../src/CMakeWorkflow.Execution.Evidence/Toolchains/WorkflowToolSelection.cs)

```csharp
public sealed record WorkflowToolSelection(string? Origin, string? Version, string? ArtifactSha256, string BinarySha256);
```

#### `WorkflowToolchainIdentity`

Source: [src/CMakeWorkflow.Execution.Evidence/Toolchains/WorkflowToolchainIdentity.cs](../../src/CMakeWorkflow.Execution.Evidence/Toolchains/WorkflowToolchainIdentity.cs#L5)

```csharp
public sealed record WorkflowToolchainIdentity(string BuildDirectory, string CMake, string? Ninja, string Compiler, string? Sdk, string? EnvironmentProfileId, string Generator, string Fingerprint)
{
    public CMakeWorkflow.CMake.Toolchains.LinuxToolchainIdentity? Linux { get; init; }
}
```

### Namespace `CMakeWorkflow.Core`

#### `WorkflowProfileAnalysis`

Source: [src/CMakeWorkflow.Execution.Evidence/Profiling/WorkflowProfileAnalysis.cs](../../src/CMakeWorkflow.Execution.Evidence/Profiling/WorkflowProfileAnalysis.cs)

```csharp
public sealed record WorkflowProfileAnalysis(string Status, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Core.WorkflowProfileMeasurement> Measurements);
```

#### `WorkflowProfileEvidence`

Source: [src/CMakeWorkflow.Execution.Evidence/Profiling/WorkflowProfileEvidence.cs](../../src/CMakeWorkflow.Execution.Evidence/Profiling/WorkflowProfileEvidence.cs)

```csharp
public sealed record WorkflowProfileEvidence(string CaptureId, string Backend, string Mode, string Status, int ExitCode, System.DateTimeOffset StartedAt, System.DateTimeOffset FinishedAt, string Executable, string ExecutableSha256, string RawTrace, string RawTraceSha256, string? CounterConfiguration, string? CounterConfigurationSha256, int? TargetProcessId, System.DateTimeOffset? TargetStartedAt, System.DateTimeOffset? TargetFinishedAt, string EventSource, string LaunchModel, string StartGuarantee, string Attribution, System.Collections.Generic.IReadOnlyList<string> SupportedModes, System.Collections.Generic.IReadOnlyList<string> RawFormats, string? CpuSet, string? CpuAffinityLauncher, string? MemoryStallEvent, string? PmcEvents, int PmcInterval, long TimeoutTicks)
{
    public CMakeWorkflow.Core.WorkflowProfileAnalysis? Analysis { get; init; }
}
```

#### `WorkflowProfileMeasurement`

Source: [src/CMakeWorkflow.Execution.Evidence/Profiling/WorkflowProfileAnalysis.cs](../../src/CMakeWorkflow.Execution.Evidence/Profiling/WorkflowProfileAnalysis.cs)

```csharp
public sealed record WorkflowProfileMeasurement(string Name, string Unit, double Value, string? Variant, string Method);
```

## CMakeWorkflow.Execution.Persistence

### Namespace `CMakeWorkflow.CMake.Serialization`

#### `WorkflowJson`

Source: [src/CMakeWorkflow.Execution.Persistence/Serialization/WorkflowJson.cs](../../src/CMakeWorkflow.Execution.Persistence/Serialization/WorkflowJson.cs#L9)

```csharp
public class WorkflowJson : System.Text.Json.Serialization.JsonSerializerContext
{
}
```

## CMakeWorkflow.Host

### Namespace `CMakeWorkflow.Host.Campaigns`

#### `CampaignExecutionResult`

Source: [src/CMakeWorkflow.Host/Campaigns/CampaignExecutionResult.cs](../../src/CMakeWorkflow.Host/Campaigns/CampaignExecutionResult.cs#L5)

```csharp
public sealed record CampaignExecutionResult(int SchemaVersion, string Kind, string Status, int ExitCode, string? ArtifactDirectory);
```

#### `CampaignFuzzMergeRequest`

Source: [src/CMakeWorkflow.Host/Campaigns/CampaignFuzzMergeRequest.cs](../../src/CMakeWorkflow.Host/Campaigns/CampaignFuzzMergeRequest.cs#L5)

```csharp
public sealed record CampaignFuzzMergeRequest(string RunDirectory, string? OutputDirectory = null, bool Coverage = false);
```

#### `CampaignFuzzRunRequest`

Source: [src/CMakeWorkflow.Host/Campaigns/CampaignFuzzRunRequest.cs](../../src/CMakeWorkflow.Host/Campaigns/CampaignFuzzRunRequest.cs#L5)

```csharp
public sealed record CampaignFuzzRunRequest(string BuildDirectory, string Layer, string ResultsDirectory, string? Backend = null, string? CorpusDirectory = null, string? Configuration = null, int DurationSeconds = 60, int InputTimeoutSeconds = 15, int MaxLength = 4096, bool ReplayOnly = false);
```

#### `CampaignFuzzSeedRequest`

Source: [src/CMakeWorkflow.Host/Campaigns/CampaignFuzzSeedRequest.cs](../../src/CMakeWorkflow.Host/Campaigns/CampaignFuzzSeedRequest.cs#L5)

```csharp
public sealed record CampaignFuzzSeedRequest(string Layer, string OutputDirectory);
```

#### `CampaignFuzzTriageRequest`

Source: [src/CMakeWorkflow.Host/Campaigns/CampaignFuzzTriageRequest.cs](../../src/CMakeWorkflow.Host/Campaigns/CampaignFuzzTriageRequest.cs#L5)

```csharp
public sealed record CampaignFuzzTriageRequest(string RunDirectory);
```

#### `CampaignMutationRequest`

Source: [src/CMakeWorkflow.Host/Campaigns/CampaignMutationRequest.cs](../../src/CMakeWorkflow.Host/Campaigns/CampaignMutationRequest.cs#L5)

```csharp
public sealed record CampaignMutationRequest(string SourceDirectory, string? ReportPath = null, string Suite = "all", string Compiler = "c++", string Seed = "496833221358", int Cases = 48, int Steps = 48, int TimeoutSeconds = 30);
```

#### `CampaignWeakMemoryRequest`

Source: [src/CMakeWorkflow.Host/Campaigns/CampaignWeakMemoryRequest.cs](../../src/CMakeWorkflow.Host/Campaigns/CampaignWeakMemoryRequest.cs#L5)

```csharp
public sealed record CampaignWeakMemoryRequest(string SourceDirectory, string RelacyDirectory, string? ReportPath = null, string Protocol = "all", string Compiler = "c++", int TimeoutSeconds = 60);
```

### Namespace `CMakeWorkflow.Host.History`

#### `HistoryCompareRequest`

Source: [src/CMakeWorkflow.Host/History/HistoryCompareRequest.cs](../../src/CMakeWorkflow.Host/History/HistoryCompareRequest.cs#L5)

```csharp
public sealed record HistoryCompareRequest(string DatabasePath, string BaselineRunId, string CandidateRunId);
```

#### `HistoryDetectRequest`

Source: [src/CMakeWorkflow.Host/History/HistoryDetectRequest.cs](../../src/CMakeWorkflow.Host/History/HistoryDetectRequest.cs#L5)

```csharp
public sealed record HistoryDetectRequest(string DatabasePath, string BaselineRunId, string CandidateRunId, string Metric, string Direction, double MinimumEffectPercent, string? Variant = null, string? Scenario = null, double Alpha = 0.05);
```

#### `HistoryImportRequest`

Source: [src/CMakeWorkflow.Host/History/HistoryImportRequest.cs](../../src/CMakeWorkflow.Host/History/HistoryImportRequest.cs#L5)

```csharp
public sealed record HistoryImportRequest(string DatabasePath, string Directory, bool Recursive = false);
```

#### `HistoryMetricsRequest`

Source: [src/CMakeWorkflow.Host/History/HistoryMetricsRequest.cs](../../src/CMakeWorkflow.Host/History/HistoryMetricsRequest.cs#L5)

```csharp
public sealed record HistoryMetricsRequest(string DatabasePath, string? RunId = null, string? Metric = null, string? Variant = null, string? Scenario = null);
```

#### `HistoryOperationRequest`

Source: [src/CMakeWorkflow.Host/History/WorkflowHistoryPolicy.cs](../../src/CMakeWorkflow.Host/History/WorkflowHistoryPolicy.cs)

```csharp
public sealed record HistoryOperationRequest(string OperationId);
```

#### `HistoryRunsPageRequest`

Source: [src/CMakeWorkflow.Host/History/HistoryRunsPageRequest.cs](../../src/CMakeWorkflow.Host/History/HistoryRunsPageRequest.cs#L5)

```csharp
public sealed record HistoryRunsPageRequest(string DatabasePath, int Limit = 50, string? Status = null, string? Since = null, string? Until = null, string? Workflow = null, string? Variant = null, string? Cursor = null);
```

#### `HistoryRunsRequest`

Source: [src/CMakeWorkflow.Host/History/HistoryRunsRequest.cs](../../src/CMakeWorkflow.Host/History/HistoryRunsRequest.cs#L5)

```csharp
public sealed record HistoryRunsRequest(string DatabasePath, int Limit = 50, string? Status = null, string? Since = null, string? Until = null, string? Workflow = null, string? Variant = null);
```

#### `HistoryShowRequest`

Source: [src/CMakeWorkflow.Host/History/HistoryShowRequest.cs](../../src/CMakeWorkflow.Host/History/HistoryShowRequest.cs#L5)

```csharp
public sealed record HistoryShowRequest(string DatabasePath, string RunId);
```

### Namespace `CMakeWorkflow.Host`

#### `HostCommand`

Assembly: `CMakeWorkflow.Hosting` (namespace retained for source compatibility).

Source: [src/CMakeWorkflow.Hosting/HostCommand.cs](../../src/CMakeWorkflow.Hosting/HostCommand.cs#L9)

```csharp
public static class HostCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct);
}
```

### Namespace `CMakeWorkflow.Host.Profiling`

#### `HistoricalProfileRenderRequest`

Source: [src/CMakeWorkflow.Host/Profiling/HistoricalProfileRenderRequest.cs](../../src/CMakeWorkflow.Host/Profiling/HistoricalProfileRenderRequest.cs#L3)

```csharp
public sealed record HistoricalProfileRenderRequest(string RunDirectory);
```

#### `HistoricalProfileRenderResponse`

Source: [src/CMakeWorkflow.Host/Profiling/HistoricalProfileRenderResponse.cs](../../src/CMakeWorkflow.Host/Profiling/HistoricalProfileRenderResponse.cs#L3)

```csharp
public sealed record HistoricalProfileRenderResponse(int SchemaVersion, string RunDirectory, string IndexFile, string SamplingSummaryFile, string FramePointerSummaryFile, int FlamegraphCount);
```

#### `ProfileAnalysis`

Source: [src/CMakeWorkflow.Host/Profiling/ProfileAnalysis.cs](../../src/CMakeWorkflow.Host/Profiling/ProfileAnalysis.cs#L5)

```csharp
public sealed record ProfileAnalysis(int SchemaVersion, string RunDirectory, string AnalysisFile);
```

#### `ProfileAnalyzeRequest`

Source: [src/CMakeWorkflow.Host/Profiling/ProfileAnalyzeRequest.cs](../../src/CMakeWorkflow.Host/Profiling/ProfileAnalyzeRequest.cs#L5)

```csharp
public sealed record ProfileAnalyzeRequest(string RunDirectory);
```

#### `ProfilePreparation`

Source: [src/CMakeWorkflow.Host/Profiling/ProfilePreparation.cs](../../src/CMakeWorkflow.Host/Profiling/ProfilePreparation.cs#L5)

```csharp
public sealed record ProfilePreparation(int SchemaVersion, string Manifest, string ManifestSha256, string ResultsDirectory);
```

#### `ProfilePrepareRequest`

Source: [src/CMakeWorkflow.Host/Profiling/ProfilePrepareRequest.cs](../../src/CMakeWorkflow.Host/Profiling/ProfilePrepareRequest.cs#L6)

```csharp
public sealed record ProfilePrepareRequest(string RequestId, string ResultsDirectory, string Target, System.Collections.Generic.List<CMakeWorkflow.Host.Profiling.ProfileVariantRequest> Variants, int Repeats = 3, double TimeoutSeconds = 300, string Backend = "auto", string Mode = "cpu", string? Configuration = null, string? SourceDirectory = null, string? ConfigurePreset = null, string[]? Arguments = null, string? PmcEvents = null, int? PmcInterval = null, string? MemoryStallEvent = null);
```

#### `ProfileReplayPrepareRequest`

Source: [src/CMakeWorkflow.Host/Profiling/ProfileReplayPrepareRequest.cs](../../src/CMakeWorkflow.Host/Profiling/ProfileReplayPrepareRequest.cs#L5)

```csharp
public sealed record ProfileReplayPrepareRequest(string RequestId, string ResultsDirectory, string BaselineDirectory, string CandidateDirectory, string NodeId, string? CaseName = null, int HarnessIndex = 0, string Backend = "auto", double TimeoutSeconds = 300);
```

#### `ProfileReplayRequest`

Source: [src/CMakeWorkflow.Host/Profiling/ProfileReplayRequest.cs](../../src/CMakeWorkflow.Host/Profiling/ProfileReplayRequest.cs#L7)

```csharp
public sealed record ProfileReplayRequest(string BaselineDirectory, string CandidateDirectory, string NodeId, string ResultsDirectory, string? CaseName = null, int HarnessIndex = 0, string Backend = "auto", double TimeoutSeconds = 300);
```

#### `ProfileReplayResponse`

Source: [src/CMakeWorkflow.Host/Profiling/ProfileReplayResponse.cs](../../src/CMakeWorkflow.Host/Profiling/ProfileReplayResponse.cs#L5)

```csharp
public sealed record ProfileReplayResponse(int SchemaVersion, string RunDirectory, string AnalysisFile);
```

#### `ProfileVariantRequest`

Source: [src/CMakeWorkflow.Host/Profiling/ProfileVariantRequest.cs](../../src/CMakeWorkflow.Host/Profiling/ProfileVariantRequest.cs#L7)

```csharp
public sealed record ProfileVariantRequest(string Name, string BuildDirectory, CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding? Toolchain = null);
```

### Namespace `CMakeWorkflow.Host.Protocol`

#### `ApplicationError`

Source: [src/CMakeWorkflow.Host/Protocol/ApplicationError.cs](../../src/CMakeWorkflow.Host/Protocol/ApplicationError.cs#L5)

```csharp
public sealed record ApplicationError(string Code, string Message);
```

#### `HostInfo`

Source: [src/CMakeWorkflow.Host/Protocol/HostInfo.cs](../../src/CMakeWorkflow.Host/Protocol/HostInfo.cs#L7)

```csharp
public sealed record HostInfo(int ProtocolVersion, int ProcessId, string WorkspaceDirectory, string[] Capabilities, System.Collections.Generic.List<CMakeWorkflow.Tooling.Tools.ToolingProfileView> Profiles);
```

#### `HostJson`

Source: [src/CMakeWorkflow.Host/Protocol/HostJson.cs](../../src/CMakeWorkflow.Host/Protocol/HostJson.cs#L24)

```csharp
public class HostJson : System.Text.Json.Serialization.JsonSerializerContext
{
}
```

#### `IHostNotifications`

Source: [src/CMakeWorkflow.Host/Protocol/IHostNotifications.cs](../../src/CMakeWorkflow.Host/Protocol/IHostNotifications.cs#L7)

```csharp
public interface IHostNotifications
{
    void Progress(CMakeWorkflow.Host.Provisioning.DoctorProgress progress);
    void FixProgress(CMakeWorkflow.Host.Provisioning.FixProgress progress);
}
```

#### `IHostRpc`

Source: [src/CMakeWorkflow.Host/Protocol/ApplicationProtocol.cs](../../src/CMakeWorkflow.Host/Protocol/ApplicationProtocol.cs#L16), [src/CMakeWorkflow.Host/Protocol/HostProtocol.cs](../../src/CMakeWorkflow.Host/Protocol/HostProtocol.cs#L11)

```csharp
public interface IHostRpc
{
    System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.ExperimentDependencyResult> ExperimentDependenciesAsync(CMakeWorkflow.Contracts.Workflows.ExperimentDependencyRequest request, System.Threading.CancellationToken ct);
    System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.ExperimentHostResources> GetExperimentResourcesAsync(CMakeWorkflow.Contracts.Workflows.ExperimentResourceRequest request, System.Threading.CancellationToken ct);
    System.Threading.Tasks.Task<long> WriteExperimentSourceChunkAsync(CMakeWorkflow.Contracts.Workflows.ExperimentSourceChunk request, System.Threading.CancellationToken ct);
    System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.ExperimentStageReceipt> StageExperimentAsync(CMakeWorkflow.Contracts.Workflows.ExperimentStageRequest request, System.Threading.CancellationToken ct);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.WorkflowPreflightResult> WorkflowPreflightAsync(CMakeWorkflow.Host.Workflows.WorkflowPreflightRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<System.Text.Json.JsonElement> ExecutionReportAsync(CMakeWorkflow.Host.Workflows.OperationGetRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationReference> ExecutionStartAsync(CMakeWorkflow.Host.Workflows.ExecutionStartRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationReference> WorkflowStartAsync(CMakeWorkflow.Host.Workflows.WorkflowStartRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationCancelResult> OperationCancelAsync(CMakeWorkflow.Host.Workflows.OperationCancelRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.RecoveryInspectionView> WorkflowResumeAsync(CMakeWorkflow.Host.Workflows.WorkflowResumeRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.RecoveryInspectionView> WorkflowResumeExecuteAsync(CMakeWorkflow.Host.Workflows.WorkflowResumeRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationEventsPage> OperationEventsAsync(CMakeWorkflow.Host.Workflows.OperationEventsRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.RecoveryInspectionView> RecoveryInspectAsync(CMakeWorkflow.Host.Workflows.RecoveryInspectRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.RecoveryInspectionView> RecoveryReconcileAsync(CMakeWorkflow.Host.Workflows.RecoveryReconcileRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationReference> OperationFindAsync(CMakeWorkflow.Host.Workflows.OperationFindRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationListPage> OperationListAsync(CMakeWorkflow.Host.Workflows.OperationListRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationOverview> OperationOverviewAsync(CMakeWorkflow.Host.Workflows.OperationGetRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationReference> OperationGetAsync(CMakeWorkflow.Host.Workflows.OperationGetRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.CMake.Reporting.WorkflowReportSnapshot> OperationReportAsync(CMakeWorkflow.Host.Workflows.OperationGetRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationArtifactList> OperationArtifactListAsync(CMakeWorkflow.Host.Workflows.OperationArtifactListRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationArtifactChunk> OperationArtifactReadAsync(CMakeWorkflow.Host.Workflows.OperationArtifactChunkRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.ObservedBuildContext> ContextInspectAsync(CMakeWorkflow.Host.Workflows.ContextInspectRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.TargetResolutionView> TargetResolveAsync(CMakeWorkflow.Host.Workflows.TargetResolveRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.CMake.Planning.WorkflowPlanView> WorkflowPlanAsync(CMakeWorkflow.Host.Workflows.WorkflowPlanRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.ProfilePreparation> ProfilePrepareAsync(CMakeWorkflow.Host.Profiling.ProfilePrepareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.BenchmarkPreparation> BenchmarkPrepareAsync(CMakeWorkflow.Host.Recipes.BenchmarkPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.ProfileRecipePreparation> ProfileRecipePrepareAsync(CMakeWorkflow.Host.Recipes.ProfileRecipePrepareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.TestMatrixPreparation> TestMatrixPrepareAsync(CMakeWorkflow.Host.Recipes.TestMatrixPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.BuildMatrixPreparation> BuildMatrixPrepareAsync(CMakeWorkflow.Host.Recipes.BuildMatrixPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.BenchmarkMatrixPreparation> BenchmarkMatrixPrepareAsync(CMakeWorkflow.Host.Recipes.BenchmarkMatrixPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.ProfileAnalysis> ProfileAnalyzeAsync(CMakeWorkflow.Host.Profiling.ProfileAnalyzeRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.HistoricalProfileRenderResponse> HistoricalProfileRenderAsync(CMakeWorkflow.Host.Profiling.HistoricalProfileRenderRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.TargetPreparation> TargetPrepareAsync(CMakeWorkflow.Host.Workflows.TargetPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.ProfilePreparation> ProfileReplayPrepareAsync(CMakeWorkflow.Host.Profiling.ProfileReplayPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.ProfileReplayResponse> ProfileReplayAsync(CMakeWorkflow.Host.Profiling.ProfileReplayRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignMutationAsync(CMakeWorkflow.Host.Campaigns.CampaignMutationRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignWeakMemoryAsync(CMakeWorkflow.Host.Campaigns.CampaignWeakMemoryRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignFuzzSeedAsync(CMakeWorkflow.Host.Campaigns.CampaignFuzzSeedRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignFuzzRunAsync(CMakeWorkflow.Host.Campaigns.CampaignFuzzRunRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.CampaignRecoveryStatus> CampaignInspectAsync(CMakeWorkflow.Contracts.Workflows.CampaignRecoveryRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.CampaignRecoveryStatus> CampaignResumeAsync(CMakeWorkflow.Contracts.Workflows.CampaignRecoveryRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignFuzzTriageAsync(CMakeWorkflow.Host.Campaigns.CampaignFuzzTriageRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignFuzzMergeAsync(CMakeWorkflow.Host.Campaigns.CampaignFuzzMergeRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.CMake.Reporting.WorkflowReportSnapshot> RunGetAsync(CMakeWorkflow.Host.Workflows.RunGetRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Contracts.History.HistoryIndexStatus> HistoryIndexStatusAsync(CMakeWorkflow.Host.History.HistoryOperationRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Contracts.History.HistoryIndexStatus> HistoryRetryIndexAsync(CMakeWorkflow.Host.History.HistoryOperationRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.History.Models.HistoryImportResult> HistoryImportAsync(CMakeWorkflow.Host.History.HistoryImportRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.History.HistoryRunPage> HistoryRunsPageAsync(CMakeWorkflow.Host.History.HistoryRunsPageRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryRun>> HistoryRunsAsync(CMakeWorkflow.Host.History.HistoryRunsRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.History.Models.HistoryDetail> HistoryShowAsync(CMakeWorkflow.Host.History.HistoryShowRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryMeasurement>> HistoryMetricsAsync(CMakeWorkflow.Host.History.HistoryMetricsRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryMeasurement>> HistoryQueryAsync(CMakeWorkflow.Host.History.HistoryMetricsRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.History.Analysis.HistoryDifference>> HistoryCompareAsync(CMakeWorkflow.Host.History.HistoryCompareRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.History.Analysis.HistoryDetectionReport> HistoryDetectAsync(CMakeWorkflow.Host.History.HistoryDetectRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Protocol.HostInfo> InitializeAsync(CMakeWorkflow.Host.Protocol.InitializeRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Tools.ToolingPlan> DoctorAsync(CMakeWorkflow.Host.Provisioning.DoctorRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Provisioning.FixPlan> PlanFixAsync(CMakeWorkflow.Host.Provisioning.PlanFixRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Toolchains.ToolchainInventory> ToolchainsDiscoverAsync(CMakeWorkflow.Host.Toolchains.ToolchainDiscoverRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Toolchains.ToolchainResolution> ToolchainsResolveAsync(CMakeWorkflow.Host.Toolchains.ToolchainResolveRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Toolchains.DeveloperEnvironmentSnapshot> ToolchainsInspectEnvironmentAsync(CMakeWorkflow.Host.Toolchains.ToolchainInspectEnvironmentRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Environment.HostPreparationPlan> EnvironmentPlanAsync(CMakeWorkflow.Host.Provisioning.EnvironmentPlanRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Environment.HostPreparationResult> EnvironmentApplyAsync(CMakeWorkflow.Host.Provisioning.EnvironmentApplyRequest request, System.Threading.CancellationToken cancellationToken);
    System.Threading.Tasks.Task<CMakeWorkflow.Host.Provisioning.FixResult> ApplyFixAsync(CMakeWorkflow.Host.Provisioning.ApplyFixRequest request, System.Threading.CancellationToken cancellationToken);
}
```

#### `InitializeRequest`

Source: [src/CMakeWorkflow.Host/Protocol/InitializeRequest.cs](../../src/CMakeWorkflow.Host/Protocol/InitializeRequest.cs#L7)

```csharp
public sealed record InitializeRequest(int ProtocolVersion, string WorkspaceDirectory);
```

### Namespace `CMakeWorkflow.Host.Provisioning`

#### `ApplyFixRequest`

Source: [src/CMakeWorkflow.Host/Provisioning/ApplyFixRequest.cs](../../src/CMakeWorkflow.Host/Provisioning/ApplyFixRequest.cs#L5)

```csharp
public sealed record ApplyFixRequest(string OperationId, string PlanId);
```

#### `DoctorProgress`

Source: [src/CMakeWorkflow.Host/Provisioning/DoctorProgress.cs](../../src/CMakeWorkflow.Host/Provisioning/DoctorProgress.cs#L7)

```csharp
public sealed record DoctorProgress(string OperationId, int Sequence, string Stage, CMakeWorkflow.Tooling.Tools.ToolStatus? Tool);
```

#### `DoctorRequest`

Source: [src/CMakeWorkflow.Host/Provisioning/DoctorRequest.cs](../../src/CMakeWorkflow.Host/Provisioning/DoctorRequest.cs#L5)

```csharp
public sealed record DoctorRequest(string OperationId, string[] Profiles, string? InstallDirectory)
{
    public CMakeWorkflow.Tooling.Tools.ToolResolutionPolicy? ResolutionPolicy { get; init; }
}
```

#### `EnvironmentApplyRequest`

Source: [src/CMakeWorkflow.Host/Provisioning/EnvironmentApplyRequest.cs](../../src/CMakeWorkflow.Host/Provisioning/EnvironmentApplyRequest.cs#L5)

```csharp
public sealed record EnvironmentApplyRequest(string RequirementsPath, string ApprovalSha256, bool AllowSystemChanges);
```

#### `EnvironmentPlanRequest`

Source: [src/CMakeWorkflow.Host/Provisioning/EnvironmentPlanRequest.cs](../../src/CMakeWorkflow.Host/Provisioning/EnvironmentPlanRequest.cs#L5)

```csharp
public sealed record EnvironmentPlanRequest(string RequirementsPath);
```

#### `FixCoordinator`

Source: [src/CMakeWorkflow.Host/Provisioning/FixCoordinator.cs](../../src/CMakeWorkflow.Host/Provisioning/FixCoordinator.cs#L8)

```csharp
public sealed class FixCoordinator(string? lockDirectory = null) : System.IDisposable
{
    public System.IDisposable? TryAcquire();
    public void Dispose();
}
```

#### `FixPlan`

Source: [src/CMakeWorkflow.Host/Provisioning/FixPlan.cs](../../src/CMakeWorkflow.Host/Provisioning/FixPlan.cs#L7)

```csharp
public sealed record FixPlan(int SchemaVersion, string PlanId, System.DateTimeOffset ExpiresAt, CMakeWorkflow.Tooling.Tools.ToolingPlan Plan, string? RunDirectory = null, string? RunSnapshot = null);
```

#### `FixProgress`

Source: [src/CMakeWorkflow.Host/Provisioning/FixProgress.cs](../../src/CMakeWorkflow.Host/Provisioning/FixProgress.cs#L5)

```csharp
public sealed record FixProgress(string OperationId, int Sequence, string Stage, string? Tool, string? Message);
```

#### `FixResult`

Source: [src/CMakeWorkflow.Host/Provisioning/FixResult.cs](../../src/CMakeWorkflow.Host/Provisioning/FixResult.cs#L7)

```csharp
public sealed record FixResult(int SchemaVersion, string Status, CMakeWorkflow.Tooling.Tools.ToolingResult? Installation, CMakeWorkflow.Tooling.Tools.ToolingPlan? Verification, string[] Diagnostics, bool ReadyToResume = false);
```

#### `PlanFixRequest`

Source: [src/CMakeWorkflow.Host/Provisioning/PlanFixRequest.cs](../../src/CMakeWorkflow.Host/Provisioning/PlanFixRequest.cs#L7)

```csharp
public sealed record PlanFixRequest(string[] Profiles, string? InstallDirectory, CMakeWorkflow.Tooling.Tools.PackageManagerKind PackageManager = Auto, bool AllowFallback = true, string? RunDirectory = null, CMakeWorkflow.Tooling.VisualStudio.VisualStudioSetupRequest? VisualStudio = null)
{
    public CMakeWorkflow.Tooling.Tools.ToolResolutionPolicy? ResolutionPolicy { get; init; }
}
```

### Namespace `CMakeWorkflow.Host.Recipes`

#### `BenchmarkMatrixPreparation`

Source: [src/CMakeWorkflow.Host/Recipes/BenchmarkMatrixPreparation.cs](../../src/CMakeWorkflow.Host/Recipes/BenchmarkMatrixPreparation.cs#L5)

```csharp
public sealed record BenchmarkMatrixPreparation(int SchemaVersion, string Manifest, string ManifestSha256);
```

#### `BenchmarkMatrixPrepareRequest`

Source: [src/CMakeWorkflow.Host/Recipes/BenchmarkMatrixPrepareRequest.cs](../../src/CMakeWorkflow.Host/Recipes/BenchmarkMatrixPrepareRequest.cs#L7)

```csharp
public sealed record BenchmarkMatrixPrepareRequest(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.BenchmarkMatrixRecipeV1 Recipe);
```

#### `BenchmarkPreparation`

Source: [src/CMakeWorkflow.Host/Recipes/BenchmarkPreparation.cs](../../src/CMakeWorkflow.Host/Recipes/BenchmarkPreparation.cs#L5)

```csharp
public sealed record BenchmarkPreparation(int SchemaVersion, string Manifest, string ManifestSha256);
```

#### `BenchmarkPrepareRequest`

Source: [src/CMakeWorkflow.Host/Recipes/BenchmarkPrepareRequest.cs](../../src/CMakeWorkflow.Host/Recipes/BenchmarkPrepareRequest.cs#L7)

```csharp
public sealed record BenchmarkPrepareRequest(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.BenchmarkRecipeV1 Recipe);
```

#### `BuildMatrixPreparation`

Source: [src/CMakeWorkflow.Host/Recipes/BuildMatrixPreparation.cs](../../src/CMakeWorkflow.Host/Recipes/BuildMatrixPreparation.cs#L5)

```csharp
public sealed record BuildMatrixPreparation(int SchemaVersion, string Manifest, string ManifestSha256);
```

#### `BuildMatrixPrepareRequest`

Source: [src/CMakeWorkflow.Host/Recipes/BuildMatrixPrepareRequest.cs](../../src/CMakeWorkflow.Host/Recipes/BuildMatrixPrepareRequest.cs#L7)

```csharp
public sealed record BuildMatrixPrepareRequest(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.BuildMatrixRecipeV1 Recipe);
```

#### `ProfileRecipePreparation`

Source: [src/CMakeWorkflow.Host/Recipes/ProfileRecipePreparation.cs](../../src/CMakeWorkflow.Host/Recipes/ProfileRecipePreparation.cs#L5)

```csharp
public sealed record ProfileRecipePreparation(int SchemaVersion, string Manifest, string ManifestSha256);
```

#### `ProfileRecipePrepareRequest`

Source: [src/CMakeWorkflow.Host/Recipes/ProfileRecipePrepareRequest.cs](../../src/CMakeWorkflow.Host/Recipes/ProfileRecipePrepareRequest.cs#L7)

```csharp
public sealed record ProfileRecipePrepareRequest(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.ProfileRecipeV1 Recipe);
```

#### `TestMatrixPreparation`

Source: [src/CMakeWorkflow.Host/Recipes/TestMatrixPreparation.cs](../../src/CMakeWorkflow.Host/Recipes/TestMatrixPreparation.cs#L5)

```csharp
public sealed record TestMatrixPreparation(int SchemaVersion, string Manifest, string ManifestSha256);
```

#### `TestMatrixPrepareRequest`

Source: [src/CMakeWorkflow.Host/Recipes/TestMatrixPrepareRequest.cs](../../src/CMakeWorkflow.Host/Recipes/TestMatrixPrepareRequest.cs#L7)

```csharp
public sealed record TestMatrixPrepareRequest(string RequestId, string OutputPath, CMakeWorkflow.Contracts.Recipes.TestMatrixRecipeV1 Recipe);
```

### Namespace `CMakeWorkflow.Host.Sessions`

#### `DoctorSession`

Source: [src/CMakeWorkflow.Host/Sessions/ApplicationSession.cs](../../src/CMakeWorkflow.Host/Sessions/ApplicationSession.cs#L20), [src/CMakeWorkflow.Host/Sessions/BenchmarkSession.cs](../../src/CMakeWorkflow.Host/Sessions/BenchmarkSession.cs#L10), [src/CMakeWorkflow.Host/Sessions/DoctorSession.cs](../../src/CMakeWorkflow.Host/Sessions/DoctorSession.cs#L12), [src/CMakeWorkflow.Host/Sessions/EnvironmentSession.cs](../../src/CMakeWorkflow.Host/Sessions/EnvironmentSession.cs#L7), [src/CMakeWorkflow.Host/Sessions/ExecutionSession.cs](../../src/CMakeWorkflow.Host/Sessions/ExecutionSession.cs#L5), [src/CMakeWorkflow.Host/Sessions/FixSession.cs](../../src/CMakeWorkflow.Host/Sessions/FixSession.cs#L9), [src/CMakeWorkflow.Host/Sessions/ProcessExecutionSession.cs](../../src/CMakeWorkflow.Host/Sessions/ProcessExecutionSession.cs#L7), [src/CMakeWorkflow.Host/Sessions/ProfileAnalysisSession.cs](../../src/CMakeWorkflow.Host/Sessions/ProfileAnalysisSession.cs#L9), [src/CMakeWorkflow.Host/Sessions/ProfileReplayPreparationSession.cs](../../src/CMakeWorkflow.Host/Sessions/ProfileReplayPreparationSession.cs#L12), [src/CMakeWorkflow.Host/Sessions/ProfileSession.cs](../../src/CMakeWorkflow.Host/Sessions/ProfileSession.cs#L13), [src/CMakeWorkflow.Host/Sessions/RecipeSession.cs](../../src/CMakeWorkflow.Host/Sessions/RecipeSession.cs#L13), [src/CMakeWorkflow.Host/Sessions/TargetCampaignSession.cs](../../src/CMakeWorkflow.Host/Sessions/TargetCampaignSession.cs#L19), [src/CMakeWorkflow.Host/Sessions/ToolchainSession.cs](../../src/CMakeWorkflow.Host/Sessions/ToolchainSession.cs#L7), [src/CMakeWorkflow.Host/Sessions/WorkflowPreflightSession.cs](../../src/CMakeWorkflow.Host/Sessions/WorkflowPreflightSession.cs#L9)

```csharp
public sealed class DoctorSession(System.Func<string, CMakeWorkflow.Tooling.Tools.ToolingService> createTooling, System.Func<CMakeWorkflow.Host.Provisioning.DoctorProgress, System.Threading.Tasks.Task> progress, System.Threading.CancellationToken disconnected, CMakeWorkflow.Host.Provisioning.FixCoordinator fixes, System.Func<CMakeWorkflow.Host.Provisioning.FixProgress, System.Threading.Tasks.Task> fixProgress, System.TimeProvider? timeProvider = null, CMakeWorkflow.Host.Workflows.DurableExecutionCoordinator? durableExecutions = null) : CMakeWorkflow.Host.Protocol.IHostRpc
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.ExperimentDependencyResult> ExperimentDependenciesAsync(CMakeWorkflow.Contracts.Workflows.ExperimentDependencyRequest request, System.Threading.CancellationToken ct);
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.ExperimentHostResources> GetExperimentResourcesAsync(CMakeWorkflow.Contracts.Workflows.ExperimentResourceRequest request, System.Threading.CancellationToken ct);
    public System.Threading.Tasks.Task<long> WriteExperimentSourceChunkAsync(CMakeWorkflow.Contracts.Workflows.ExperimentSourceChunk request, System.Threading.CancellationToken ct);
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.ExperimentStageReceipt> StageExperimentAsync(CMakeWorkflow.Contracts.Workflows.ExperimentStageRequest request, System.Threading.CancellationToken ct);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationReference> WorkflowStartAsync(CMakeWorkflow.Host.Workflows.WorkflowStartRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationCancelResult> OperationCancelAsync(CMakeWorkflow.Host.Workflows.OperationCancelRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.RecoveryInspectionView> RecoveryInspectAsync(CMakeWorkflow.Host.Workflows.RecoveryInspectRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.RecoveryInspectionView> RecoveryReconcileAsync(CMakeWorkflow.Host.Workflows.RecoveryReconcileRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.RecoveryInspectionView> WorkflowResumeAsync(CMakeWorkflow.Host.Workflows.WorkflowResumeRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.RecoveryInspectionView> WorkflowResumeExecuteAsync(CMakeWorkflow.Host.Workflows.WorkflowResumeRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationEventsPage> OperationEventsAsync(CMakeWorkflow.Host.Workflows.OperationEventsRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationListPage> OperationListAsync(CMakeWorkflow.Host.Workflows.OperationListRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationReference> OperationFindAsync(CMakeWorkflow.Host.Workflows.OperationFindRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationReference> OperationGetAsync(CMakeWorkflow.Host.Workflows.OperationGetRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationOverview> OperationOverviewAsync(CMakeWorkflow.Host.Workflows.OperationGetRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Reporting.WorkflowReportSnapshot> OperationReportAsync(CMakeWorkflow.Host.Workflows.OperationGetRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationArtifactList> OperationArtifactListAsync(CMakeWorkflow.Host.Workflows.OperationArtifactListRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationArtifactChunk> OperationArtifactReadAsync(CMakeWorkflow.Host.Workflows.OperationArtifactChunkRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.ObservedBuildContext> ContextInspectAsync(CMakeWorkflow.Host.Workflows.ContextInspectRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Build.TargetResolutionView> TargetResolveAsync(CMakeWorkflow.Host.Workflows.TargetResolveRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Planning.WorkflowPlanView> WorkflowPlanAsync(CMakeWorkflow.Host.Workflows.WorkflowPlanRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Reporting.WorkflowReportSnapshot> RunGetAsync(CMakeWorkflow.Host.Workflows.RunGetRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.History.HistoryIndexStatus> HistoryIndexStatusAsync(CMakeWorkflow.Host.History.HistoryOperationRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.History.HistoryIndexStatus> HistoryRetryIndexAsync(CMakeWorkflow.Host.History.HistoryOperationRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.History.Models.HistoryImportResult> HistoryImportAsync(CMakeWorkflow.Host.History.HistoryImportRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.History.HistoryRunPage> HistoryRunsPageAsync(CMakeWorkflow.Host.History.HistoryRunsPageRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryRun>> HistoryRunsAsync(CMakeWorkflow.Host.History.HistoryRunsRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.History.Models.HistoryDetail> HistoryShowAsync(CMakeWorkflow.Host.History.HistoryShowRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryMeasurement>> HistoryMetricsAsync(CMakeWorkflow.Host.History.HistoryMetricsRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryMeasurement>> HistoryQueryAsync(CMakeWorkflow.Host.History.HistoryMetricsRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<System.Collections.Generic.List<CMakeWorkflow.History.Analysis.HistoryDifference>> HistoryCompareAsync(CMakeWorkflow.Host.History.HistoryCompareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.History.Analysis.HistoryDetectionReport> HistoryDetectAsync(CMakeWorkflow.Host.History.HistoryDetectRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.BenchmarkPreparation> BenchmarkPrepareAsync(CMakeWorkflow.Host.Recipes.BenchmarkPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task DrainAsync();
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Protocol.HostInfo> InitializeAsync(CMakeWorkflow.Host.Protocol.InitializeRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Tools.ToolingPlan> DoctorAsync(CMakeWorkflow.Host.Provisioning.DoctorRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Environment.HostPreparationPlan> EnvironmentPlanAsync(CMakeWorkflow.Host.Provisioning.EnvironmentPlanRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Environment.HostPreparationResult> EnvironmentApplyAsync(CMakeWorkflow.Host.Provisioning.EnvironmentApplyRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationReference> ExecutionStartAsync(CMakeWorkflow.Host.Workflows.ExecutionStartRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Provisioning.FixPlan> PlanFixAsync(CMakeWorkflow.Host.Provisioning.PlanFixRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Provisioning.FixResult> ApplyFixAsync(CMakeWorkflow.Host.Provisioning.ApplyFixRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<System.Text.Json.JsonElement> ExecutionReportAsync(CMakeWorkflow.Host.Workflows.OperationGetRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.ProfileAnalysis> ProfileAnalyzeAsync(CMakeWorkflow.Host.Profiling.ProfileAnalyzeRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.HistoricalProfileRenderResponse> HistoricalProfileRenderAsync(CMakeWorkflow.Host.Profiling.HistoricalProfileRenderRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.ProfilePreparation> ProfilePrepareAsync(CMakeWorkflow.Host.Profiling.ProfilePrepareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.ProfileRecipePreparation> ProfileRecipePrepareAsync(CMakeWorkflow.Host.Recipes.ProfileRecipePrepareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.TestMatrixPreparation> TestMatrixPrepareAsync(CMakeWorkflow.Host.Recipes.TestMatrixPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.BuildMatrixPreparation> BuildMatrixPrepareAsync(CMakeWorkflow.Host.Recipes.BuildMatrixPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Recipes.BenchmarkMatrixPreparation> BenchmarkMatrixPrepareAsync(CMakeWorkflow.Host.Recipes.BenchmarkMatrixPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.TargetPreparation> TargetPrepareAsync(CMakeWorkflow.Host.Workflows.TargetPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.ProfilePreparation> ProfileReplayPrepareAsync(CMakeWorkflow.Host.Profiling.ProfileReplayPrepareRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Profiling.ProfileReplayResponse> ProfileReplayAsync(CMakeWorkflow.Host.Profiling.ProfileReplayRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignMutationAsync(CMakeWorkflow.Host.Campaigns.CampaignMutationRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignWeakMemoryAsync(CMakeWorkflow.Host.Campaigns.CampaignWeakMemoryRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignFuzzSeedAsync(CMakeWorkflow.Host.Campaigns.CampaignFuzzSeedRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignFuzzRunAsync(CMakeWorkflow.Host.Campaigns.CampaignFuzzRunRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.CampaignRecoveryStatus> CampaignInspectAsync(CMakeWorkflow.Contracts.Workflows.CampaignRecoveryRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.CampaignRecoveryStatus> CampaignResumeAsync(CMakeWorkflow.Contracts.Workflows.CampaignRecoveryRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignFuzzTriageAsync(CMakeWorkflow.Host.Campaigns.CampaignFuzzTriageRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Campaigns.CampaignExecutionResult> CampaignFuzzMergeAsync(CMakeWorkflow.Host.Campaigns.CampaignFuzzMergeRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Toolchains.ToolchainInventory> ToolchainsDiscoverAsync(CMakeWorkflow.Host.Toolchains.ToolchainDiscoverRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Toolchains.ToolchainResolution> ToolchainsResolveAsync(CMakeWorkflow.Host.Toolchains.ToolchainResolveRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Toolchains.DeveloperEnvironmentSnapshot> ToolchainsInspectEnvironmentAsync(CMakeWorkflow.Host.Toolchains.ToolchainInspectEnvironmentRequest request, System.Threading.CancellationToken cancellationToken);
    public System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.WorkflowPreflightResult> WorkflowPreflightAsync(CMakeWorkflow.Host.Workflows.WorkflowPreflightRequest request, System.Threading.CancellationToken cancellationToken);
}
```

### Namespace `CMakeWorkflow.Host.Toolchains`

#### `ToolchainDiscoverRequest`

Source: [src/CMakeWorkflow.Host/Toolchains/ToolchainDiscoverRequest.cs](../../src/CMakeWorkflow.Host/Toolchains/ToolchainDiscoverRequest.cs#L5)

```csharp
public sealed record ToolchainDiscoverRequest();
```

#### `ToolchainInspectEnvironmentRequest`

Source: [src/CMakeWorkflow.Host/Toolchains/ToolchainInspectEnvironmentRequest.cs](../../src/CMakeWorkflow.Host/Toolchains/ToolchainInspectEnvironmentRequest.cs#L7)

```csharp
public sealed record ToolchainInspectEnvironmentRequest(CMakeWorkflow.Tooling.Toolchains.DeveloperEnvironmentRequest Environment);
```

#### `ToolchainResolveRequest`

Source: [src/CMakeWorkflow.Host/Toolchains/ToolchainResolveRequest.cs](../../src/CMakeWorkflow.Host/Toolchains/ToolchainResolveRequest.cs#L7)

```csharp
public sealed record ToolchainResolveRequest(CMakeWorkflow.Tooling.Toolchains.ToolchainSelection Selection);
```

#### `WorkflowToolchainProvider`

Source: [src/CMakeWorkflow.Host/Toolchains/WorkflowToolchainProvider.cs](../../src/CMakeWorkflow.Host/Toolchains/WorkflowToolchainProvider.cs)

```csharp
public sealed class WorkflowToolchainProvider : CMakeWorkflow.CMake.Toolchains.IWorkflowToolchainProvider
{
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Toolchains.WorkflowToolchainRuntime> ResolveAsync(CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding binding, System.Threading.CancellationToken ct);
}
```

#### `WindowsWorkflowToolchainProvider`

Source: [src/CMakeWorkflow.Host/Toolchains/WindowsWorkflowToolchainProvider.cs](../../src/CMakeWorkflow.Host/Toolchains/WindowsWorkflowToolchainProvider.cs#L15)

```csharp
public sealed class WindowsWorkflowToolchainProvider : CMakeWorkflow.CMake.Toolchains.IWorkflowToolchainProvider
{
    public System.Threading.Tasks.Task<CMakeWorkflow.CMake.Toolchains.WorkflowToolchainRuntime> ResolveAsync(CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding binding, System.Threading.CancellationToken ct);
}
```

### Namespace `CMakeWorkflow.Host.Transport`

#### `HostConnection`

Creates header-delimited JSON-RPC connections using closed source-generated Host DTOs.

No local targets are registered and listening has not started. The caller configures the session and owns disposal.
Application failures use code 1001 with ApplicationError data; no CLR exception graph crosses the wire.

Source: [src/CMakeWorkflow.Host/Transport/HostConnection.cs](../../src/CMakeWorkflow.Host/Transport/HostConnection.cs#L14)

```csharp
public static class HostConnection
{
    public static StreamJsonRpc.JsonRpc Create(System.IO.Stream stream);
    public static StreamJsonRpc.JsonRpc Create(System.IO.Stream input, System.IO.Stream output);
}
```

#### `HostServer`

Hosts initialized RPC sessions and shared durable execution coordinators.

Source: [src/CMakeWorkflow.Host/Transport/HostServer.cs](../../src/CMakeWorkflow.Host/Transport/HostServer.cs#L15)

```csharp
public static class HostServer
{
    public static System.Threading.Tasks.Task RunStdioAsync(System.IO.Stream input, System.IO.Stream output, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task RunAsync(string endpoint, System.Threading.CancellationToken ct);
}
```

#### `LocalTransport`

Source: [src/CMakeWorkflow.Host/Transport/LocalTransport.cs](../../src/CMakeWorkflow.Host/Transport/LocalTransport.cs#L9)

```csharp
public static class LocalTransport
{
    public static string PipeName(string endpoint);
    public static void ValidateUnixEndpoint(string endpoint);
    public static System.Threading.Tasks.Task<System.IO.Stream> ConnectAsync(string endpoint, System.Threading.CancellationToken ct);
}
```

#### `StdioBridge`

A byte tunnel to a persistent Host, with no ownership of that Host.

Source: [src/CMakeWorkflow.Host/Transport/StdioBridge.cs](../../src/CMakeWorkflow.Host/Transport/StdioBridge.cs#L6)

```csharp
public static class StdioBridge
{
    public static System.Threading.Tasks.Task RunAsync(string endpoint, System.IO.Stream input, System.IO.Stream output, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task ForwardAsync(System.IO.Stream input, System.IO.Stream output, System.IO.Stream connection, System.Threading.CancellationToken ct);
}
```

### Namespace `CMakeWorkflow.Host.Workflows`

#### `AcceptedWorkflow`

Source: [src/CMakeWorkflow.Host/Workflows/AcceptedWorkflow.cs](../../src/CMakeWorkflow.Host/Workflows/AcceptedWorkflow.cs#L7)

```csharp
public sealed record AcceptedWorkflow(string WorkspaceId, string OperationId, string ClientRequestId, string RequestDigest, string ManifestSha256, string ManifestBaseDirectory, string State);
```

#### `ContextInspectRequest`

Source: [src/CMakeWorkflow.Host/Workflows/ContextInspectRequest.cs](../../src/CMakeWorkflow.Host/Workflows/ContextInspectRequest.cs#L5)

```csharp
public sealed record ContextInspectRequest(string BuildDirectory);
```

#### `DurableAcceptanceStore`

Transactional workspace ledger for immutable acceptance, dispatch evidence and recovery.

The caller must authorize the workspace and own/dispose this store connection; do not share it concurrently. Acceptance
commits exact snapshot bytes and request identity. Dispatch authorization is a separate one-way boundary. Only a
verified runner checkpoint binds possible external effects; authorization alone does not prove launch. Results
reservations and uncertain attempts survive failure. This store does not launch processes, prove quiescence or clean run
files.

Source: [src/CMakeWorkflow.Host/Workflows/DurableAcceptanceStore.cs](../../src/CMakeWorkflow.Host/Workflows/DurableAcceptanceStore.cs#L18)

```csharp
public sealed class DurableAcceptanceStore : System.IDisposable
{
    public string WorkspaceId { get; }
    public DurableAcceptanceStore(string workspaceDirectory, bool readOnly = false);
    public CMakeWorkflow.Host.Workflows.AcceptedWorkflow Accept(string clientRequestId, string manifestPath, string expectedManifestSha256, int jobs, string resultsDirectory);
    public string GetDomainKind(string operationId);
    public CMakeWorkflow.Host.Workflows.OperationListPage ListOperations(CMakeWorkflow.Host.Workflows.OperationListRequest request, System.Threading.CancellationToken ct = default);
    public CMakeWorkflow.Host.Workflows.AcceptedWorkflow? Find(string clientRequestId);
    public CMakeWorkflow.Host.Workflows.AcceptedWorkflow? Get(string operationId);
    public CMakeWorkflow.Host.Workflows.DurableAcceptanceStore.RecoveryInspection InspectRecovery(string operationId);
    public CMakeWorkflow.Host.Workflows.DurableAcceptanceStore.RecoveryInspection Reconcile(string operationId, long expectedRevision, string decision, string note);
    public CMakeWorkflow.Host.Workflows.DurableAcceptanceStore.RecoveryInspection AdmitResume(string operationId, long expectedRevision);
    public string ClaimResumeAttempt(string operationId, string runDirectory, string? expectedCheckpointSha256 = null);
    public CMakeWorkflow.Host.Workflows.DurableAcceptanceStore.CancellationDecision RequestCancellation(string operationId, long expectedRevision);
    public void ReserveResultsDirectory(string operationId, string resultsDirectory);
    public CMakeWorkflow.Host.Workflows.AcceptedWorkflow AuthorizeDispatch(string operationId);
    public string ConfirmRunnerCheckpoint(string operationId, string runDirectory);
    public CMakeWorkflow.Host.Workflows.DurableAcceptanceStore.Finalization? GetFinalization(string operationId);
    public CMakeWorkflow.Host.Workflows.DurableAcceptanceStore.Finalization FinalizeExecution(string operationId, string runDirectory, int exitCode);
    public (string RunDirectory, string CheckpointSha256)? GetDispatchCheckpoint(string operationId);
    public byte[] GetSnapshot(string operationId);
    public void Dispose();
}
```

#### `DurableAcceptanceStore.CancellationDecision`

Source: [src/CMakeWorkflow.Host/Workflows/DurableAcceptanceStore.cs](../../src/CMakeWorkflow.Host/Workflows/DurableAcceptanceStore.cs#L926)

```csharp
public sealed record CancellationDecision(string OperationId, string State, long Revision, bool Requested);
```

#### `DurableAcceptanceStore.Finalization`

Source: [src/CMakeWorkflow.Host/Workflows/DurableAcceptanceStore.cs](../../src/CMakeWorkflow.Host/Workflows/DurableAcceptanceStore.cs#L1242)

```csharp
public sealed record Finalization(string RunDirectory, string ReportSha256, string State, int ExitCode);
```

#### `DurableAcceptanceStore.RecoveryInspection`

Source: [src/CMakeWorkflow.Host/Workflows/DurableAcceptanceStore.cs](../../src/CMakeWorkflow.Host/Workflows/DurableAcceptanceStore.cs#L595)

```csharp
public sealed record RecoveryInspection(string OperationId, string AcceptanceState, string? TerminalState, bool CancellationRequested, string? RunDirectory, string? CheckpointSha256, string? Decision, long Revision, string? Note);
```

#### `DurableExecutionCoordinator`

Owns background execution tasks independently of individual RPC connections.

Accepted work is linked to the supplied Host shutdown token, never the submitting request token. The in-memory task map
prevents duplicate scheduling here; executor file leases and ledger transitions guard cross-process execution. The Host
owner signals shutdown and drains tasks before disposing shared resources. Background failures are observed and logged;
they do not manufacture terminal success/failure evidence for an uncertain runner.

Source: [src/CMakeWorkflow.Host/Workflows/DurableExecutionCoordinator.cs](../../src/CMakeWorkflow.Host/Workflows/DurableExecutionCoordinator.cs#L16)

```csharp
public sealed class DurableExecutionCoordinator(System.Threading.CancellationToken shutdown) : System.IDisposable
{
    public CMakeWorkflow.Host.Workflows.OperationReference Start(string workspace, CMakeWorkflow.Host.Workflows.WorkflowStartRequest request);
    public CMakeWorkflow.Host.Workflows.OperationReference StartProcess(string workspace, CMakeWorkflow.Host.Workflows.ExecutionStartRequest request);
    public void Resume(string workspace, string operationId);
    public CMakeWorkflow.Host.Workflows.DurableAcceptanceStore.CancellationDecision Cancel(string workspace, string operationId, long expectedRevision);
    public bool IsActive(string workspaceId, string operationId);
    public System.Threading.Tasks.Task DrainAsync();
    public void Dispose();
}
```

#### `DurableRunnerDispatchGate`

Binds a runner checkpoint immediately before external dispatch.

The caller must hold the runner lease and have durably persisted running intent. This gate acquires no execution lease
and neither schedules work nor changes acceptance authorization.

Source: [src/CMakeWorkflow.Host/Workflows/DurableRunnerDispatchGate.cs](../../src/CMakeWorkflow.Host/Workflows/DurableRunnerDispatchGate.cs#L10)

```csharp
public sealed class DurableRunnerDispatchGate(string workspace, string operationId)
{
    public System.Threading.Tasks.Task ConfirmAsync(string runDirectory, System.Threading.CancellationToken cancellationToken);
}
```

#### `DurableWorkflowExecutor`

Host-owned CMake execution bridge across durable acceptance and runner evidence.

The operation file lease covers validation, dispatch authorization, runner lifetime and finalization. The runner also
owns its run-directory lease. Cancellation is the coordinator execution token, not an RPC token. Exceptions preserve
unresolved state; only verified normal runner returns can finalize an operation.

Source: [src/CMakeWorkflow.Host/Workflows/DurableWorkflowExecutor.cs](../../src/CMakeWorkflow.Host/Workflows/DurableWorkflowExecutor.cs#L20)

```csharp
public static class DurableWorkflowExecutor
{
    public static System.Threading.Tasks.Task<int> ExecuteResumedAsync(string workspace, string operationId, System.Threading.CancellationToken cancellationToken);
    public static System.Threading.Tasks.Task<int> ExecuteAcceptedAsync(string workspace, string operationId, string clientRequestId, string originalManifestPath, string expectedManifestHash, int jobs, string resultsDirectory, System.Threading.CancellationToken cancellationToken, System.Func<string, System.Threading.CancellationToken, System.Threading.Tasks.Task>? faultBarrier = null);
}
```

#### `ExecutionStartRequest`

Source: [src/CMakeWorkflow.Host/Workflows/ExecutionStartRequest.cs](../../src/CMakeWorkflow.Host/Workflows/ExecutionStartRequest.cs#L6)

```csharp
public sealed record ExecutionStartRequest(string Domain, string ClientRequestId, string Manifest, string ManifestSha256, int Jobs, string ResultsDirectory);
```

#### `OperationArtifactChunk`

Source: [src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs](../../src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs#L18)

```csharp
public sealed record OperationArtifactChunk(string ArtifactId, long Offset, long TotalSize, long LastWriteUtcTicks, byte[] Content, bool Eof)
{
    public string LastWriteUtcTicksText { get; }
}
```

#### `OperationArtifactChunkRequest`

Source: [src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs](../../src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs#L8)

```csharp
public sealed record OperationArtifactChunkRequest(string OperationId, string ArtifactId, long Offset, int Count, long ExpectedSize, long ExpectedLastWriteUtcTicks)
{
    public string? ExpectedLastWriteUtcTicksText { get; init; }
}
```

#### `OperationArtifactInfo`

Source: [src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs](../../src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs#L11)

```csharp
public sealed record OperationArtifactInfo(string ArtifactId, string Kind, string? NodeId, string RelativePath, long Size, long LastWriteUtcTicks, string Sha256)
{
    public string LastWriteUtcTicksText { get; }
}
```

#### `OperationArtifactList`

Source: [src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs](../../src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs#L15)

```csharp
public sealed record OperationArtifactList(string OperationId, string ReportSha256, System.Collections.Generic.List<CMakeWorkflow.Host.Workflows.OperationArtifactInfo> Artifacts);
```

#### `OperationArtifactListRequest`

Source: [src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs](../../src/CMakeWorkflow.Host/Workflows/OperationArtifactContracts.cs#L7)

```csharp
public sealed record OperationArtifactListRequest(string OperationId);
```

#### `OperationCancelRequest`

Source: [src/CMakeWorkflow.Host/Workflows/OperationCancelRequest.cs](../../src/CMakeWorkflow.Host/Workflows/OperationCancelRequest.cs#L5)

```csharp
public sealed record OperationCancelRequest(string OperationId, long ExpectedRevision);
```

#### `OperationCancelResult`

Source: [src/CMakeWorkflow.Host/Workflows/OperationCancelResult.cs](../../src/CMakeWorkflow.Host/Workflows/OperationCancelResult.cs#L5)

```csharp
public sealed record OperationCancelResult(string OperationId, string State, long Revision, bool Requested);
```

#### `OperationEventReplay`

Reads operation audit/progress journals; events never authorize recovery dispatch.

Source: [src/CMakeWorkflow.Host/Workflows/OperationEventReplay.cs](../../src/CMakeWorkflow.Host/Workflows/OperationEventReplay.cs#L11)

```csharp
public static class OperationEventReplay
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.Host.Workflows.OperationEventsPage> ReadJournalAsync(string journalPath, string operationId, long afterSequence, int limit, System.Threading.CancellationToken ct);
}
```

#### `OperationEventsPage`

Source: [src/CMakeWorkflow.Host/Workflows/OperationEventsPage.cs](../../src/CMakeWorkflow.Host/Workflows/OperationEventsPage.cs#L7)

```csharp
public sealed record OperationEventsPage(string OperationId, long AfterSequence, long NextSequence, bool HasMore, System.Collections.Generic.List<CMakeWorkflow.CMake.Recovery.WorkflowEvent> Events);
```

#### `OperationEventsRequest`

Source: [src/CMakeWorkflow.Host/Workflows/OperationEventsRequest.cs](../../src/CMakeWorkflow.Host/Workflows/OperationEventsRequest.cs#L5)

```csharp
public sealed record OperationEventsRequest(string OperationId, long AfterSequence = 0, int Limit = 100);
```

#### `OperationFindRequest`

Source: [src/CMakeWorkflow.Host/Workflows/OperationFindRequest.cs](../../src/CMakeWorkflow.Host/Workflows/OperationFindRequest.cs#L5)

```csharp
public sealed record OperationFindRequest(string ClientRequestId);
```

#### `OperationGetRequest`

Source: [src/CMakeWorkflow.Host/Workflows/OperationGetRequest.cs](../../src/CMakeWorkflow.Host/Workflows/OperationGetRequest.cs#L5)

```csharp
public sealed record OperationGetRequest(string OperationId);
```

#### `OperationListPage`

Source: [src/CMakeWorkflow.Host/Workflows/OperationListPage.cs](../../src/CMakeWorkflow.Host/Workflows/OperationListPage.cs#L6)

```csharp
public sealed record OperationListPage(int SchemaVersion, System.Collections.Generic.List<CMakeWorkflow.Host.Workflows.OperationReference> Items, string? NextCursor);
```

#### `OperationListRequest`

Query durable operations in this initialized workspace, newest first.

Cursor pagination excludes later admissions; mutable operation states may change between pages.

Source: [src/CMakeWorkflow.Host/Workflows/OperationListRequest.cs](../../src/CMakeWorkflow.Host/Workflows/OperationListRequest.cs#L7)

```csharp
public sealed record OperationListRequest(int Limit = 50, string? State = null, string? Domain = null, string? Cursor = null);
```

#### `OperationNodeView`

Source: [src/CMakeWorkflow.Host/Workflows/OperationOverview.cs](../../src/CMakeWorkflow.Host/Workflows/OperationOverview.cs#L18)

```csharp
public sealed record OperationNodeView(string Id, string Kind, string Status, System.Collections.Generic.List<string> Dependencies, System.DateTimeOffset? StartedAt, System.DateTimeOffset? FinishedAt, int? ExitCode, string? Error, string? Stdout, string? Stderr);
```

#### `OperationOverview`

A durable read projection, independent of CMake and process report schemas.

Node information exists only after the Host verifies finalization and report bytes. During execution the only
authoritative read state is the operation admission/cancellation state; use operations/events for live progress.

Source: [src/CMakeWorkflow.Host/Workflows/OperationOverview.cs](../../src/CMakeWorkflow.Host/Workflows/OperationOverview.cs#L11)

```csharp
public sealed record OperationOverview(int SchemaVersion, CMakeWorkflow.Host.Workflows.OperationReference Operation, bool IsFinalized, string? RunDirectory, string? ReportSha256, System.DateTimeOffset? StartedAt, System.DateTimeOffset? FinishedAt, string? Error, string? HostId, string? EnvironmentFingerprint, System.Collections.Generic.List<CMakeWorkflow.Host.Workflows.OperationNodeView> Nodes)
{
    public string? SourceSnapshotId { get; init; }
}
```

#### `OperationReference`

Source: [src/CMakeWorkflow.Host/Workflows/OperationReference.cs](../../src/CMakeWorkflow.Host/Workflows/OperationReference.cs#L5)

```csharp
public sealed record OperationReference(string WorkspaceId, string OperationId, string ClientRequestId, string Kind, string State, string ManifestSha256, string ManifestBaseDirectory);
```

#### `RecoveryInspectRequest`

Source: [src/CMakeWorkflow.Host/Workflows/RecoveryInspectRequest.cs](../../src/CMakeWorkflow.Host/Workflows/RecoveryInspectRequest.cs#L5)

```csharp
public sealed record RecoveryInspectRequest(string OperationId);
```

#### `RecoveryInspectionView`

Source: [src/CMakeWorkflow.Host/Workflows/RecoveryInspectionView.cs](../../src/CMakeWorkflow.Host/Workflows/RecoveryInspectionView.cs#L5)

```csharp
public sealed record RecoveryInspectionView(string OperationId, string AcceptanceState, string? TerminalState, bool CancellationRequested, string? RunDirectory, string? CheckpointSha256, string? Decision, long Revision, string? Note);
```

#### `RecoveryReconcileRequest`

Source: [src/CMakeWorkflow.Host/Workflows/RecoveryReconcileRequest.cs](../../src/CMakeWorkflow.Host/Workflows/RecoveryReconcileRequest.cs#L5)

```csharp
public sealed record RecoveryReconcileRequest(string OperationId, long ExpectedRevision, string Decision, string Note, bool ConfirmedQuiescent);
```

#### `RunGetRequest`

Source: [src/CMakeWorkflow.Host/Workflows/RunGetRequest.cs](../../src/CMakeWorkflow.Host/Workflows/RunGetRequest.cs#L5)

```csharp
public sealed record RunGetRequest(string RunDirectory);
```

#### `TargetPreparation`

Source: [src/CMakeWorkflow.Host/Workflows/TargetPreparation.cs](../../src/CMakeWorkflow.Host/Workflows/TargetPreparation.cs#L5)

```csharp
public sealed record TargetPreparation(int SchemaVersion, string Manifest, string ManifestSha256, string ResultsDirectory);
```

#### `TargetPrepareRequest`

Source: [src/CMakeWorkflow.Host/Workflows/TargetPrepareRequest.cs](../../src/CMakeWorkflow.Host/Workflows/TargetPrepareRequest.cs#L8)

```csharp
public sealed record TargetPrepareRequest(string RequestId, string ResultsDirectory, string Action, string BuildDirectory, string? Target = null, string? SecondTarget = null, string? Configuration = null, string[]? Arguments = null, string[]? SecondArguments = null, CMakeWorkflow.Contracts.Workflows.WorkflowToolchainBinding? Toolchain = null);
```

#### `TargetResolveRequest`

Source: [src/CMakeWorkflow.Host/Workflows/TargetResolveRequest.cs](../../src/CMakeWorkflow.Host/Workflows/TargetResolveRequest.cs#L5)

```csharp
public sealed record TargetResolveRequest(string BuildDirectory, string Target, string? Configuration = null);
```

#### `WorkflowPlanRequest`

Source: [src/CMakeWorkflow.Host/Workflows/WorkflowPlanRequest.cs](../../src/CMakeWorkflow.Host/Workflows/WorkflowPlanRequest.cs#L5)

```csharp
public sealed record WorkflowPlanRequest(string Manifest, string[]? Only = null, string? ControllerBuildDirectory = null);
```

#### `WorkflowPreflightDiagnostic`

Source: [src/CMakeWorkflow.Host/Workflows/WorkflowPreflight.cs](../../src/CMakeWorkflow.Host/Workflows/WorkflowPreflight.cs#L12)

```csharp
public sealed record WorkflowPreflightDiagnostic(string Severity, string Message);
```

#### `WorkflowPreflightNode`

Source: [src/CMakeWorkflow.Host/Workflows/WorkflowPreflight.cs](../../src/CMakeWorkflow.Host/Workflows/WorkflowPreflight.cs#L14)

```csharp
public sealed record WorkflowPreflightNode(string Id, string Kind, string Target, string BuildDirectory, string? Configuration, System.Collections.Generic.List<string> Dependencies, System.Collections.Generic.List<string> Resources, bool Exclusive, string ObservedState, System.Collections.Generic.List<CMakeWorkflow.Host.Workflows.WorkflowPreflightDiagnostic> Diagnostics);
```

#### `WorkflowPreflightRequest`

Source: [src/CMakeWorkflow.Host/Workflows/WorkflowPreflight.cs](../../src/CMakeWorkflow.Host/Workflows/WorkflowPreflight.cs#L9)

```csharp
public sealed record WorkflowPreflightRequest(string Manifest, string ManifestSha256, int Jobs, string ResultsDirectory)
{
    public System.Collections.Generic.IReadOnlyList<string>? Only { get; init; }
    public CMakeWorkflow.Contracts.History.HistoryPolicy? HistoryPolicy { get; init; }
}
```

#### `WorkflowPreflightResult`

Source: [src/CMakeWorkflow.Host/Workflows/WorkflowPreflight.cs](../../src/CMakeWorkflow.Host/Workflows/WorkflowPreflight.cs#L22)

```csharp
public sealed record WorkflowPreflightResult(int SchemaVersion, string Manifest, string ManifestSha256, int Jobs, string ResultsDirectory, bool Valid, System.Collections.Generic.List<CMakeWorkflow.Host.Workflows.WorkflowPreflightNode> Nodes)
{
    public System.Collections.Generic.IReadOnlyList<string>? Only { get; init; }
    public CMakeWorkflow.Contracts.History.HistoryPolicy? HistoryPolicy { get; init; }
}
```

#### `WorkflowResumeRequest`

Source: [src/CMakeWorkflow.Host/Workflows/WorkflowResumeRequest.cs](../../src/CMakeWorkflow.Host/Workflows/WorkflowResumeRequest.cs#L5)

```csharp
public sealed record WorkflowResumeRequest(string OperationId, long ExpectedRevision, bool ConfirmedQuiescent);
```

#### `WorkflowStartRequest`

Source: [src/CMakeWorkflow.Host/Workflows/WorkflowStartRequest.cs](../../src/CMakeWorkflow.Host/Workflows/WorkflowStartRequest.cs#L5)

```csharp
public sealed record WorkflowStartRequest(string ClientRequestId, string Manifest, string ManifestSha256, int Jobs, string ResultsDirectory)
{
    public System.Collections.Generic.IReadOnlyList<string>? Only { get; init; }
    public CMakeWorkflow.Contracts.History.HistoryPolicy? HistoryPolicy { get; init; }
}
```

## CMakeWorkflow.Profiling

### Namespace `CMakeWorkflow.Profiling.Analysis`

#### `EtwAnalysisResult`

Source: [src/CMakeWorkflow.Profiling/Analysis/EtwAnalysisResult.cs](../../src/CMakeWorkflow.Profiling/Analysis/EtwAnalysisResult.cs#L5)

```csharp
public sealed record EtwAnalysisResult(string EventDump, string Summary, string Samples, int CpuSamples, int ContextSwitchesIn, int ReadyEvents);
```

#### `EtwTraceAnalyzer`

Source: [src/CMakeWorkflow.Profiling/Analysis/EtwTraceAnalyzer.cs](../../src/CMakeWorkflow.Profiling/Analysis/EtwTraceAnalyzer.cs#L14)

```csharp
public sealed class EtwTraceAnalyzer(CMakeWorkflow.Profiling.Capture.IProfileProcess? process = null)
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Profiling.Analysis.EtwAnalysisResult> AnalyzeAsync(string trace, string outputDirectory, string captureId, string executable, int? targetProcessId, System.DateTimeOffset? targetStartedAt, System.DateTimeOffset? targetFinishedAt, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Profiling.Analysis.EtwAnalysisResult> ParseXmlAsync(string dump, string outputDirectory, string captureId, string executable, int? targetProcessId, System.DateTimeOffset? targetStartedAt, System.DateTimeOffset? targetFinishedAt, System.Threading.CancellationToken ct);
}
```

#### `PerfSchedulerAnalyzer`

Source: [src/CMakeWorkflow.Profiling/Analysis/PerfSchedulerAnalyzer.cs](../../src/CMakeWorkflow.Profiling/Analysis/PerfSchedulerAnalyzer.cs#L11)

```csharp
public static class PerfSchedulerAnalyzer
{
    public static System.Threading.Tasks.Task<int> ParseAsync(System.IO.TextReader reader, System.IO.TextWriter writer, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task<string> AnalyzeAsync(string raw, string directory, string captureId, System.Threading.CancellationToken ct);
}
```

#### `PerfStackAnalyzer`

Source: [src/CMakeWorkflow.Profiling/Analysis/PerfStackAnalyzer.cs](../../src/CMakeWorkflow.Profiling/Analysis/PerfStackAnalyzer.cs#L7)

```csharp
public static class PerfStackAnalyzer
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.Profiling.Analysis.StackEvidence> ParseAsync(System.IO.TextReader reader, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task<string> AnalyzeAsync(string trace, string directory, string captureId, System.Threading.CancellationToken ct);
}
```

#### `ProfileAnalyzer`

Source: [src/CMakeWorkflow.Profiling/Analysis/ProfileAnalyzer.cs](../../src/CMakeWorkflow.Profiling/Analysis/ProfileAnalyzer.cs#L12)

```csharp
public static class ProfileAnalyzer
{
    public static System.Threading.Tasks.Task<int> AnalyzeAsync(string directory, System.Threading.CancellationToken ct, bool emitResultPath = true);
}
```

#### `StackEvidence`

Source: [src/CMakeWorkflow.Profiling/Analysis/StackEvidence.cs](../../src/CMakeWorkflow.Profiling/Analysis/StackEvidence.cs#L9)

```csharp
public sealed class StackEvidence
{
    public int Samples { get; }
    public string AnalysisStatus { get; }
    public void RecordParseQuality(bool nonempty, int rejected, int truncated);
    public void Add(System.Collections.Generic.IReadOnlyList<string> leafFirst);
    public System.Text.Json.Nodes.JsonObject ToJson(string backend, string captureId);
}
```

### Namespace `CMakeWorkflow.Profiling.Backends`

#### `LinuxPerfBackend`

Source: [src/CMakeWorkflow.Profiling/Backends/LinuxPerfBackend.cs](../../src/CMakeWorkflow.Profiling/Backends/LinuxPerfBackend.cs#L6)

```csharp
public sealed class LinuxPerfBackend(CMakeWorkflow.Profiling.Capture.IProfileProcess process) : CMakeWorkflow.Profiling.Capture.IProfilerBackend
{
    public CMakeWorkflow.Profiling.Capture.ProfileCapabilities Capabilities { get; }
    public System.Threading.Tasks.Task<CMakeWorkflow.Profiling.Capture.ProfileResult> CaptureAsync(CMakeWorkflow.Profiling.Capture.ProfileRequest request, System.Threading.CancellationToken cancellationToken);
}
```

#### `MacInstrumentsBackend`

Source: [src/CMakeWorkflow.Profiling/Backends/MacInstrumentsBackend.cs](../../src/CMakeWorkflow.Profiling/Backends/MacInstrumentsBackend.cs#L6)

```csharp
public sealed class MacInstrumentsBackend(CMakeWorkflow.Profiling.Capture.IProfileProcess process) : CMakeWorkflow.Profiling.Capture.IProfilerBackend
{
    public CMakeWorkflow.Profiling.Capture.ProfileCapabilities Capabilities { get; }
    public System.Threading.Tasks.Task<CMakeWorkflow.Profiling.Capture.ProfileResult> CaptureAsync(CMakeWorkflow.Profiling.Capture.ProfileRequest request, System.Threading.CancellationToken cancellationToken);
}
```

#### `WindowsEtwBackend`

Source: [src/CMakeWorkflow.Profiling/Backends/WindowsEtwBackend.cs](../../src/CMakeWorkflow.Profiling/Backends/WindowsEtwBackend.cs#L6)

```csharp
public sealed class WindowsEtwBackend(CMakeWorkflow.Profiling.Capture.IProfileProcess process) : CMakeWorkflow.Profiling.Capture.IProfilerBackend
{
    public CMakeWorkflow.Profiling.Capture.ProfileCapabilities Capabilities { get; }
    public System.Threading.Tasks.Task<CMakeWorkflow.Profiling.Capture.ProfileResult> CaptureAsync(CMakeWorkflow.Profiling.Capture.ProfileRequest request, System.Threading.CancellationToken cancellationToken);
}
```

### Namespace `CMakeWorkflow.Profiling.Capture`

#### `IProfileProcess`

Source: [src/CMakeWorkflow.Profiling/Capture/IProfileProcess.cs](../../src/CMakeWorkflow.Profiling/Capture/IProfileProcess.cs#L7)

```csharp
public interface IProfileProcess
{
    System.Threading.Tasks.Task<CMakeWorkflow.Core.CommandResult> RunAsync(string executable, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory, System.TimeSpan timeout, System.Collections.Generic.IReadOnlyDictionary<string, string?>? environment, System.Threading.CancellationToken cancellationToken);
}
```

#### `IProfilerBackend`

Source: [src/CMakeWorkflow.Profiling/Capture/IProfilerBackend.cs](../../src/CMakeWorkflow.Profiling/Capture/IProfilerBackend.cs#L5)

```csharp
public interface IProfilerBackend
{
    CMakeWorkflow.Profiling.Capture.ProfileCapabilities Capabilities { get; }
    System.Threading.Tasks.Task<CMakeWorkflow.Profiling.Capture.ProfileResult> CaptureAsync(CMakeWorkflow.Profiling.Capture.ProfileRequest request, System.Threading.CancellationToken cancellationToken);
}
```

#### `ProfileArtifactHash`

Source: [src/CMakeWorkflow.Profiling/Capture/ProfileArtifactHash.cs](../../src/CMakeWorkflow.Profiling/Capture/ProfileArtifactHash.cs#L9)

```csharp
public static class ProfileArtifactHash
{
    public static System.Threading.Tasks.Task<string> Sha256Async(string path, System.Threading.CancellationToken ct);
}
```

#### `ProfileCapabilities`

Source: [src/CMakeWorkflow.Profiling/Capture/ProfileCapabilities.cs](../../src/CMakeWorkflow.Profiling/Capture/ProfileCapabilities.cs#L5)

```csharp
public sealed record ProfileCapabilities(string Backend, System.Collections.Generic.IReadOnlyList<string> Modes, string EventSource, string LaunchModel, string StartGuarantee, string Attribution, System.Collections.Generic.IReadOnlyList<string> RawFormats);
```

#### `ProfileProcess`

Source: [src/CMakeWorkflow.Profiling/Capture/ProfileProcess.cs](../../src/CMakeWorkflow.Profiling/Capture/ProfileProcess.cs#L7)

```csharp
public sealed class ProfileProcess : CMakeWorkflow.Profiling.Capture.IProfileProcess
{
    public System.Threading.Tasks.Task<CMakeWorkflow.Core.CommandResult> RunAsync(string executable, System.Collections.Generic.IReadOnlyList<string> arguments, string workingDirectory, System.TimeSpan timeout, System.Collections.Generic.IReadOnlyDictionary<string, string?>? environment, System.Threading.CancellationToken cancellationToken);
}
```

#### `ProfileRequest`

Source: [src/CMakeWorkflow.Profiling/Capture/ProfileRequest.cs](../../src/CMakeWorkflow.Profiling/Capture/ProfileRequest.cs#L5)

```csharp
public sealed record ProfileRequest(string Executable, System.Collections.Generic.IReadOnlyList<string> Arguments, string WorkingDirectory, System.Collections.Generic.IReadOnlyDictionary<string, string> Environment, string OutputDirectory, string CaptureId, string Mode, System.TimeSpan Timeout, string? CpuSet = null, string? CpuAffinityLauncher = null, string? MemoryStallEvent = null, string? PmcEvents = null, int PmcInterval = 65536);
```

#### `ProfileResult`

Source: [src/CMakeWorkflow.Profiling/Capture/ProfileResult.cs](../../src/CMakeWorkflow.Profiling/Capture/ProfileResult.cs#L5)

```csharp
public sealed record ProfileResult(string Backend, string Mode, int ExitCode, string RawTrace, System.DateTimeOffset StartedAt, System.DateTimeOffset FinishedAt, string CaptureStatus, CMakeWorkflow.Profiling.Capture.ProfileCapabilities Capabilities, string Output, int? TargetProcessId = null, System.DateTimeOffset? TargetStartedAt = null, System.DateTimeOffset? TargetFinishedAt = null, string? CounterConfiguration = null);
```

#### `ProfileSession`

Source: [src/CMakeWorkflow.Profiling/Capture/ProfileSession.cs](../../src/CMakeWorkflow.Profiling/Capture/ProfileSession.cs#L9)

```csharp
public sealed class ProfileSession(string outputDirectory, string captureId)
{
    public System.Threading.Tasks.Task StartAsync(CMakeWorkflow.Profiling.Capture.ProfileCapabilities capabilities, CMakeWorkflow.Profiling.Capture.ProfileRequest request, System.Threading.CancellationToken ct);
    public System.Threading.Tasks.Task CompleteAsync(CMakeWorkflow.Profiling.Capture.ProfileResult result, System.Threading.CancellationToken ct);
    public System.Threading.Tasks.Task FailAsync(System.Exception error, System.Threading.CancellationToken ct);
}
```

### Namespace `CMakeWorkflow.Profiling.Historical`

#### `DagFlowHistoricalCapture`

Source: [src/CMakeWorkflow.Profiling/Historical/DagFlowHistoricalCapture.cs](../../src/CMakeWorkflow.Profiling/Historical/DagFlowHistoricalCapture.cs#L15)

```csharp
public static class DagFlowHistoricalCapture
{
    public static System.Threading.Tasks.Task<int> RunAsync(CMakeWorkflow.Profiling.Historical.DagFlowHistoricalOptions options, System.Threading.CancellationToken ct);
}
```

#### `DagFlowHistoricalFlamegraph`

Source: [src/CMakeWorkflow.Profiling/Historical/DagFlowHistoricalFlamegraph.cs](../../src/CMakeWorkflow.Profiling/Historical/DagFlowHistoricalFlamegraph.cs#L12)

```csharp
public static class DagFlowHistoricalFlamegraph
{
    public static System.Text.Json.Nodes.JsonObject Parse(System.IO.TextReader text, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task<System.Text.Json.Nodes.JsonObject> DecodeAsync(string perfData, string output, System.Threading.CancellationToken ct);
    public static string Svg(System.Text.Json.Nodes.JsonObject tree, string title);
}
```

#### `DagFlowHistoricalOptions`

Historical capture inputs; schedule randomization is independent of trial counts.

Omitted scheduling options retain the archived Python ordering. Seeds identify separate experiments, not independent
performance samples. Each experiment persists its complete schedule before measurements.

Source: [src/CMakeWorkflow.Profiling/Historical/DagFlowHistoricalOptions.cs](../../src/CMakeWorkflow.Profiling/Historical/DagFlowHistoricalOptions.cs#L20)

```csharp
public sealed record DagFlowHistoricalOptions(string SourceDirectory, string OutputDirectory, int TimingTrials = 5, int StatTrials = 3, int Jobs = 4, bool Resume = false, string ShuffleAlgorithm = "python-legacy", System.Collections.Generic.IReadOnlyList<uint>? Seeds = null, string ScheduleStrategy = "random-interleaved", string ShuffleScope = "block");
```

#### `DagFlowHistoricalReport`

Source: [src/CMakeWorkflow.Profiling/Historical/DagFlowHistoricalReport.cs](../../src/CMakeWorkflow.Profiling/Historical/DagFlowHistoricalReport.cs#L12)

```csharp
public static class DagFlowHistoricalReport
{
    public static System.Threading.Tasks.Task<int> RenderAsync(string directory, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task<int> RenderReportAsync(string directory, System.Action<string>? checkPath, System.Action<string>? checkMetadataRead, System.Threading.CancellationToken ct);
}
```

### Namespace `CMakeWorkflow.Profiling`

#### `ProfileCommand`

Source: [src/CMakeWorkflow.Profiling/ProfileCommand.cs](../../src/CMakeWorkflow.Profiling/ProfileCommand.cs#L12)

```csharp
public static class ProfileCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct, System.Action<string>? onRunDirectory = null);
}
```

### Namespace `CMakeWorkflow.Profiling.Replay`

#### `ProfileReplayCommand`

Source: [src/CMakeWorkflow.Profiling/Replay/ProfileReplayCommand.cs](../../src/CMakeWorkflow.Profiling/Replay/ProfileReplayCommand.cs#L15)

```csharp
public static class ProfileReplayCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct, System.Action<string>? onRunDirectory = null);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.WorkflowDocument> PrepareWorkflowAsync(CMakeWorkflow.Profiling.Replay.ProfileReplayOptions request, System.Action<string>? pathGuard, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Profiling.Replay.ProfileReplayOutcome> ReplayAsync(CMakeWorkflow.Profiling.Replay.ProfileReplayOptions request, System.Threading.CancellationToken ct, System.Action<string>? onRunDirectory = null, System.Action<string>? pathGuard = null);
}
```

#### `ProfileReplayOptions`

Source: [src/CMakeWorkflow.Profiling/Replay/ProfileReplayOptions.cs](../../src/CMakeWorkflow.Profiling/Replay/ProfileReplayOptions.cs#L5)

```csharp
public sealed record ProfileReplayOptions(string BaselineDirectory, string CandidateDirectory, string NodeId, string? CaseName = null, int HarnessIndex = 0, string Backend = "auto", string ResultsDirectory = "out/profiles", double TimeoutSeconds = 300);
```

#### `ProfileReplayOutcome`

Source: [src/CMakeWorkflow.Profiling/Replay/ProfileReplayOutcome.cs](../../src/CMakeWorkflow.Profiling/Replay/ProfileReplayOutcome.cs#L5)

```csharp
public sealed record ProfileReplayOutcome(int SchemaVersion, string RunDirectory, string AnalysisFile);
```

### Namespace `CMakeWorkflow.Profiling.Workflows`

#### `ProfileRecipeBuilder`

Validates a versioned profile recipe and derives platform-specific capture dependencies.

Pure in-memory graph construction: no filesystem access, build, target execution or profiler launch. The caller owns
manifest persistence, Host path authorization, planning and durable admission. At execution time, builds/configuration
can mutate native trees and run/profile/test commands can have external effects. Recovery must use verified checkpoints
and must not replay uncertain running nodes blindly.

Source: [src/CMakeWorkflow.Profiling/Workflows/ProfileRecipeBuilder.cs](../../src/CMakeWorkflow.Profiling/Workflows/ProfileRecipeBuilder.cs#L16)

```csharp
public static class ProfileRecipeBuilder
{
    public static CMakeWorkflow.Contracts.Workflows.WorkflowDocument Build(CMakeWorkflow.Contracts.Recipes.ProfileRecipeV1 recipe);
}
```

#### `ProfileWorkflowBuilder`

Creates configured/adopted build contexts, serial timings and exclusive profiler captures.

Pure in-memory graph construction: no filesystem access, build, target execution or profiler launch. The caller owns
manifest persistence, Host path authorization, planning and durable admission. At execution time, builds/configuration
can mutate native trees and run/profile/test commands can have external effects. Recovery must use verified checkpoints
and must not replay uncertain running nodes blindly.

Source: [src/CMakeWorkflow.Profiling/Workflows/ProfileWorkflowBuilder.cs](../../src/CMakeWorkflow.Profiling/Workflows/ProfileWorkflowBuilder.cs#L20)

```csharp
public static class ProfileWorkflowBuilder
{
    public static CMakeWorkflow.Contracts.Workflows.WorkflowDocument Build(System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Contracts.Recipes.ProfileVariant> variants, string target, string? sourceDirectory, string? configuration, string? configurePreset, int repeats, double timeoutSeconds, System.Collections.Generic.IReadOnlyList<string> arguments, string backend = "auto", string mode = "cpu", string? capturePlatform = null, string? pmcEvents = null, int? pmcInterval = null, string? memoryStallEvent = null);
}
```

#### `ProfileWorkflowExecutor`

Source: [src/CMakeWorkflow.Profiling/Workflows/ProfileWorkflowExecutor.cs](../../src/CMakeWorkflow.Profiling/Workflows/ProfileWorkflowExecutor.cs#L9)

```csharp
public sealed class ProfileWorkflowExecutor(CMakeWorkflow.Profiling.Capture.IProfileProcess? process = null) : CMakeWorkflow.Core.IWorkflowOperationExecutor
{
    public bool Supports(string kind);
    public System.Threading.Tasks.Task<CMakeWorkflow.Core.WorkflowOperationResult> ExecuteAsync(CMakeWorkflow.Core.WorkflowOperationRequest request, System.Threading.CancellationToken cancellationToken);
}
```

## CMakeWorkflow.History

### Namespace `CMakeWorkflow.History.Analysis`

#### `HistoryComparison`

Source: [src/CMakeWorkflow.History/Analysis/HistoryComparison.cs](../../src/CMakeWorkflow.History/Analysis/HistoryComparison.cs#L8)

```csharp
public static class HistoryComparison
{
    public static System.Threading.Tasks.Task<HistoryDifference> CompareWorkflowTimingAsync(string baselinePath, string baselineSha256, string candidatePath, string candidateSha256, System.Threading.CancellationToken ct);
    public static System.Collections.Generic.List<CMakeWorkflow.History.Analysis.HistoryDifference> Compare(CMakeWorkflow.History.Models.HistoryDetail baseline, CMakeWorkflow.History.Models.HistoryDetail candidate);
}
```

#### `HistoryDetection`

Source: [src/CMakeWorkflow.History/Analysis/HistoryDetection.cs](../../src/CMakeWorkflow.History/Analysis/HistoryDetection.cs#L5)

```csharp
public sealed record HistoryDetection(string Metric, string Unit, string? Variant, string? Scenario, string Method, string Status, string Reason, CMakeWorkflow.History.Analysis.HistoryStats? Baseline, CMakeWorkflow.History.Analysis.HistoryStats? Candidate, double? AbsoluteChange, double? PercentChange, double? PValue, double? AdjustedPValue, int? Permutations, bool? Exact);
```

#### `HistoryDetectionReport`

Source: [src/CMakeWorkflow.History/Analysis/HistoryDetectionReport.cs](../../src/CMakeWorkflow.History/Analysis/HistoryDetectionReport.cs#L6)

```csharp
public sealed record HistoryDetectionReport(int SchemaVersion, string BaselineRun, string CandidateRun, string Metric, string Direction, double MinimumEffectPercent, double Alpha, string Test, System.Collections.Generic.List<CMakeWorkflow.History.Analysis.HistoryDetection> Results);
```

#### `HistoryDetector`

Source: [src/CMakeWorkflow.History/Analysis/HistoryDetector.cs](../../src/CMakeWorkflow.History/Analysis/HistoryDetector.cs#L12)

```csharp
public static class HistoryDetector
{
    public static CMakeWorkflow.History.Analysis.HistoryDetectionReport Detect(CMakeWorkflow.History.Models.HistoryDetail baseline, CMakeWorkflow.History.Models.HistoryDetail candidate, string metric, string? variant, string? scenario, string direction, double minimumEffectPercent, double alpha, System.Threading.CancellationToken ct);
}
```

#### `HistoryDifference`

Source: [src/CMakeWorkflow.History/Analysis/HistoryDifference.cs](../../src/CMakeWorkflow.History/Analysis/HistoryDifference.cs#L5)

```csharp
public sealed record HistoryDifference(string Metric, string Unit, string? Variant, string? Scenario, string Method, string Status, string? Reason, CMakeWorkflow.History.Analysis.HistoryStats? Baseline, CMakeWorkflow.History.Analysis.HistoryStats? Candidate, double? AbsoluteChange, double? PercentChange);
```

#### `HistoryStats`

Source: [src/CMakeWorkflow.History/Analysis/HistoryStats.cs](../../src/CMakeWorkflow.History/Analysis/HistoryStats.cs#L5)

```csharp
public sealed record HistoryStats(int Count, double Median, double Min, double Max, double Mean, double StandardDeviation);
```

### Namespace `CMakeWorkflow.History`

#### `HistoryCommand`

Source: [src/CMakeWorkflow.History/HistoryCommand.cs](../../src/CMakeWorkflow.History/HistoryCommand.cs#L9)

```csharp
public static class HistoryCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct);
}
```

#### `HistoryRunPage`

Workspace-authorized, keyset-paginated run history.

Source: [src/CMakeWorkflow.History/HistoryRunPage.cs](../../src/CMakeWorkflow.History/HistoryRunPage.cs#L7)

```csharp
public sealed record HistoryRunPage(int SchemaVersion, System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryRun> Items, string? NextCursor);
```

### Namespace `CMakeWorkflow.History.Models`

#### `HistoryArtifact`

Source: [src/CMakeWorkflow.History/Models/HistoryArtifact.cs](../../src/CMakeWorkflow.History/Models/HistoryArtifact.cs#L5)

```csharp
public sealed record HistoryArtifact(string RunId, string? NodeId, string Type, string Path, string? Sha256, string? Metadata, bool Available = true);
```

#### `HistoryBuildEnvironment`

Source: [src/CMakeWorkflow.History/Models/HistoryBuildEnvironment.cs](../../src/CMakeWorkflow.History/Models/HistoryBuildEnvironment.cs#L5)

```csharp
public sealed record HistoryBuildEnvironment(string Directory, string? Configuration, string? Generator, string? Compiler, string? CompilerId, string? CompilerVersion, string? Flags, string Fingerprint);
```

#### `HistoryDetail`

Source: [src/CMakeWorkflow.History/Models/HistoryDetail.cs](../../src/CMakeWorkflow.History/Models/HistoryDetail.cs#L6)

```csharp
public sealed record HistoryDetail(CMakeWorkflow.History.Models.HistoryRun Run, System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryNode> Nodes, System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryMeasurement> Measurements, System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryArtifact> Artifacts);
```

#### `HistoryHostEnvironment`

Source: [src/CMakeWorkflow.History/Models/HistoryHostEnvironment.cs](../../src/CMakeWorkflow.History/Models/HistoryHostEnvironment.cs#L5)

```csharp
public sealed record HistoryHostEnvironment(string? HostId, string? CpuModel, string? Architecture, int? LogicalProcessors, int? AvailableProcessors, int? PhysicalPackages, int? PhysicalCores, string? OperatingSystem, string? KernelVersion, string? Affinity, string? Governor, string? Fingerprint);
```

#### `HistoryImportResult`

Source: [src/CMakeWorkflow.History/Models/HistoryImportResult.cs](../../src/CMakeWorkflow.History/Models/HistoryImportResult.cs#L5)

```csharp
public sealed record HistoryImportResult(int SchemaVersion, int Imported, int Unchanged, int Skipped);
```

#### `HistoryMeasurement`

Source: [src/CMakeWorkflow.History/Models/HistoryMeasurement.cs](../../src/CMakeWorkflow.History/Models/HistoryMeasurement.cs#L5)

```csharp
public sealed record HistoryMeasurement(string RunId, string? NodeId, string Metric, string Unit, double Value, string? Variant, string? Scenario, string Source, string Method, int SampleIndex, string? Workload, string? Environment)
{
    public string? Direction { get; init; }
    public CMakeWorkflow.Contracts.Workflows.BenchmarkTrial? BenchmarkTrial { get; init; }
}
```

#### `HistoryNode`

Source: [src/CMakeWorkflow.History/Models/HistoryNode.cs](../../src/CMakeWorkflow.History/Models/HistoryNode.cs#L5)

```csharp
public sealed record HistoryNode(string RunId, string Id, string Kind, string Status, double? DurationSeconds, string? Dependencies, string? BuildDirectory, string? Configuration, string? Target);
```

#### `HistoryRun`

Source: [src/CMakeWorkflow.History/Models/HistoryRun.cs](../../src/CMakeWorkflow.History/Models/HistoryRun.cs#L6)

```csharp
public sealed record HistoryRun(string Id, string Directory, string Format, string? Workflow, string? ManifestHash, string? StartedAt, string? FinishedAt, string Status, string? Revision, string SourceHash, bool SourceAvailable = true, string? HostId = null, string? EnvironmentFingerprint = null, CMakeWorkflow.History.Models.HistoryHostEnvironment? Environment = null, System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryBuildEnvironment>? BuildEnvironments = null)
{
    public string? SourceSnapshotId { get; init; }
}
```

### Namespace `CMakeWorkflow.History.Storage`

#### `HistoryStore`

Source: [src/CMakeWorkflow.History/Storage/HistoryStore.cs](../../src/CMakeWorkflow.History/Storage/HistoryStore.cs#L13)

```csharp
public sealed class HistoryStore : System.IDisposable
{
    public static string DefaultDatabasePath { get; }
    public HistoryStore(string path, bool readOnly = false);
    public System.Threading.Tasks.Task<string> ImportAsync(string directory, bool recursive, System.Action<CMakeWorkflow.History.Models.HistoryImportResult>? onComplete = null, System.Action<string>? pathGuard = null, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<CMakeWorkflow.History.Models.HistoryImportResult> ImportFinalizedWorkflowAsync(string directory, string reportSha256, System.Action<string> pathGuard, System.Threading.CancellationToken ct);
    public System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryRun> Runs(int limit, string? status, string? since, string? until, string? workflow, string? variant, System.Func<string, bool>? includeDirectory = null, System.Threading.CancellationToken ct = default);
    public CMakeWorkflow.History.HistoryRunPage RunsPage(string databaseIdentity, int limit, string? status, string? since, string? until, string? workflow, string? variant, string? cursor, System.Func<string, bool>? includeDirectory = null, System.Threading.CancellationToken ct = default);
    public CMakeWorkflow.History.Models.HistoryDetail Show(string id, System.Action<string>? validateDirectory = null, int maxMeasurements = 2147483647, System.Func<string, bool>? artifactAllowed = null, System.Threading.CancellationToken ct = default);
    public System.Collections.Generic.List<CMakeWorkflow.History.Models.HistoryMeasurement> Metrics(string? run, string? metric, string? variant, string? scenario, System.Func<string, bool>? includeDirectory = null, int maxRows = 2147483647, System.Threading.CancellationToken ct = default);
    public void Dispose();
}
```

## CMakeWorkflow.Tooling

### Namespace `CMakeWorkflow.Tooling.Provisioning`

| API | Responsibility |
| --- | --- |
| `ProvisioningEngine` | Explicit constructor registration, `DiscoverAsync`, `PlanAsync`, `ApprovalSha256`, `ApplyAsync`, `ReconcileAsync`. |
| `IProvisioningProvider`, `ProvisioningCapabilities` | Host adapter for inspection, planning, application, verification, reconciliation and binding. |
| `ProvisioningComponentId`, `ProvisioningProviderId`, `ProvisioningHost`, `ProvisioningTarget`, `ProvisioningValue` | Typed identities, platforms, ABI and named inputs or evidence. |
| `ProvisioningRequirement`, `ProvisioningCandidate`, `ProvisioningInventoryItem` | Selection constraints, registered metadata and observed inventory. |
| `ProvisioningRecipe`, `ProvisioningRequest`, `ProvisioningPlan`, `ProvisioningPlanEntry`, `ProvisioningJson` | Controller composition and source-generated plan serialization. |
| `ProvisioningAction`, `ProvisioningInvocation`, `ProvisioningMechanism`, `ProvisioningPrivilege`, `ProvisioningRecovery` | Approved effects, execution inputs, privilege and recovery guarantees. |
| `ProvisioningInstance`, `ProvisioningObservation`, `ProvisioningState`, `ProvisioningOutcome`, `ProvisioningResult` | Verified identity, evidence and typed outcomes. |
| `ProvisioningBinding`, `ProvisioningContribution`, `ProvisioningContributionKind` | Verified contributions and `ApplyTo(ProcessStartInfo)` for child execution. |

See the [provisioning architecture and extension guide](../en/toolchains/provisioning.md).

### Namespace `CMakeWorkflow.Tooling.VisualStudio`

`VisualStudioSetupService.CreateProvisioningRegistration(VisualStudioSetupRequest)`
projects an instance-scoped request into an `IProvisioningProvider` and a
`ProvisioningCandidate` for trusted host registration.

### Namespace `CMakeWorkflow.Tooling.Environment`

#### `EtwProbeResult`

Source: [src/CMakeWorkflow.Tooling/Environment/EtwProbeResult.cs](../../src/CMakeWorkflow.Tooling/Environment/EtwProbeResult.cs#L5)

```csharp
public sealed record EtwProbeResult(string Capability, string Status, int? Win32Error, string Diagnostic);
```

#### `HostFinding`

Source: [src/CMakeWorkflow.Tooling/Environment/HostFinding.cs](../../src/CMakeWorkflow.Tooling/Environment/HostFinding.cs#L5)

```csharp
public sealed record HostFinding(string Id, string Status, string? Observed, string Expected, string? Diagnostic);
```

#### `HostPreparation`

Source: [src/CMakeWorkflow.Tooling/Environment/HostPreparation.cs](../../src/CMakeWorkflow.Tooling/Environment/HostPreparation.cs#L11)

```csharp
public static class HostPreparation
{
    public static CMakeWorkflow.Tooling.Environment.HostRequirements ReadRequirements(string path);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Environment.HostPreparationPlan> InspectAsync(string path, CMakeWorkflow.Tooling.Tools.ToolingService service, CMakeWorkflow.Tooling.Tools.PackageManagerKind packageManager, string? installDirectory, System.Threading.CancellationToken ct, CMakeWorkflow.Tooling.Environment.IHostSettingsBackend? backend = null, System.Collections.Generic.IReadOnlyList<string>? cpuPaths = null, CMakeWorkflow.Tooling.Toolchains.IWindowsDevelopmentProbe? windowsProbe = null);
    public static System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostFinding> InspectMachine(CMakeWorkflow.Tooling.Environment.HostRequirements requirements, CMakeWorkflow.Tooling.Environment.IHostSettingsBackend? backend = null, System.Collections.Generic.IReadOnlyList<string>? cpuPaths = null);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Environment.HostPreparationResult> ApplyAsync(CMakeWorkflow.Tooling.Environment.HostPreparationPlan approved, CMakeWorkflow.Tooling.Tools.ToolingService service, CMakeWorkflow.Tooling.Tools.PackageManagerKind packageManager, string? installDirectory, System.Threading.CancellationToken ct, bool allowSystemChanges = false, CMakeWorkflow.Tooling.Environment.IHostSettingsBackend? backend = null, System.Collections.Generic.IReadOnlyList<string>? cpuPaths = null, string? auditDirectory = null, CMakeWorkflow.Tooling.Toolchains.IWindowsDevelopmentProbe? windowsProbe = null);
}
```

#### `HostPreparationPlan`

Source: [src/CMakeWorkflow.Tooling/Environment/HostPreparationPlan.cs](../../src/CMakeWorkflow.Tooling/Environment/HostPreparationPlan.cs#L7)

```csharp
public sealed record HostPreparationPlan(int SchemaVersion, string RequirementsSha256, string Source, CMakeWorkflow.Tooling.Tools.ToolingPlan Tools, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostFinding> Findings, bool Ready, string ApprovalSha256, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostSettingChange>? SystemChanges = null, System.Collections.Generic.IReadOnlyList<string>? CpuPolicyPaths = null);
```

#### `HostPreparationResult`

Source: [src/CMakeWorkflow.Tooling/Environment/HostPreparationResult.cs](../../src/CMakeWorkflow.Tooling/Environment/HostPreparationResult.cs#L7)

```csharp
public sealed record HostPreparationResult(int SchemaVersion, bool Ready, CMakeWorkflow.Tooling.Tools.ToolingResult? AppliedTools, CMakeWorkflow.Tooling.Environment.HostPreparationPlan Checked, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostSettingChange>? AppliedSystemChanges = null, string? AuditPath = null);
```

#### `HostRequirements`

Source: [src/CMakeWorkflow.Tooling/Environment/HostRequirements.cs](../../src/CMakeWorkflow.Tooling/Environment/HostRequirements.cs#L7)

```csharp
public sealed record HostRequirements(int SchemaVersion, string[] ToolProfiles, int? MaxPerfEventParanoid = null, string? CpuGovernor = null, string? WindowsPowerScheme = null, bool RequireWindowsMsvc = false, bool RequireWindowsSdk = false, bool RequireWindowsWpr = false);
```

#### `HostSettingChange`

Source: [src/CMakeWorkflow.Tooling/Environment/HostSettingChange.cs](../../src/CMakeWorkflow.Tooling/Environment/HostSettingChange.cs#L6)

```csharp
public sealed record HostSettingChange(string Id, string Path, string? Before, string After);
```

#### `HostSettingsProvisioner`

Source: [src/CMakeWorkflow.Tooling/Environment/HostSettingsProvisioner.cs](../../src/CMakeWorkflow.Tooling/Environment/HostSettingsProvisioner.cs#L7)

```csharp
public static class HostSettingsProvisioner
{
    public static System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostSettingChange> Plan(CMakeWorkflow.Tooling.Environment.HostRequirements requirements, CMakeWorkflow.Tooling.Environment.IHostSettingsBackend backend, System.Collections.Generic.IReadOnlyList<string>? cpuPaths = null);
    public static System.Collections.Generic.IReadOnlyList<string> EnumerateCpuPaths();
    public static void Apply(System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostSettingChange> changes, CMakeWorkflow.Tooling.Environment.IHostSettingsBackend backend, System.Threading.CancellationToken ct);
}
```

#### `IHostSettingsBackend`

Source: [src/CMakeWorkflow.Tooling/Environment/IHostSettingsBackend.cs](../../src/CMakeWorkflow.Tooling/Environment/IHostSettingsBackend.cs#L5)

```csharp
public interface IHostSettingsBackend
{
    string? Read(string path);
    void Write(string path, string value);
}
```

#### `IWindowsEtwProbe`

Source: [src/CMakeWorkflow.Tooling/Environment/IWindowsEtwProbe.cs](../../src/CMakeWorkflow.Tooling/Environment/IWindowsEtwProbe.cs#L5)

```csharp
public interface IWindowsEtwProbe
{
    CMakeWorkflow.Tooling.Environment.EtwProbeResult Probe(string capability, System.Threading.CancellationToken cancellationToken);
}
```

#### `LinuxHostSettingsBackend`

Source: [src/CMakeWorkflow.Tooling/Environment/LinuxHostSettingsBackend.cs](../../src/CMakeWorkflow.Tooling/Environment/LinuxHostSettingsBackend.cs#L5)

```csharp
public sealed class LinuxHostSettingsBackend : CMakeWorkflow.Tooling.Environment.IHostSettingsBackend
{
    public string? Read(string path);
    public void Write(string path, string value);
}
```

#### `NativeWindowsEtwProbe`

Explicit, short-lived ETW session admission probe; never stops sessions it does not own.

Source: [src/CMakeWorkflow.Tooling/Environment/NativeWindowsEtwProbe.cs](../../src/CMakeWorkflow.Tooling/Environment/NativeWindowsEtwProbe.cs#L9)

```csharp
public sealed class NativeWindowsEtwProbe : CMakeWorkflow.Tooling.Environment.IWindowsEtwProbe
{
    public CMakeWorkflow.Tooling.Environment.EtwProbeResult Probe(string capability, System.Threading.CancellationToken cancellationToken);
}
```

#### `ProvisioningAuditEntry`

Source: [src/CMakeWorkflow.Tooling/Environment/ProvisioningAuditEntry.cs](../../src/CMakeWorkflow.Tooling/Environment/ProvisioningAuditEntry.cs#L5)

```csharp
public sealed record ProvisioningAuditEntry(System.DateTimeOffset At, string ApprovalSha256, string RequirementsSha256, string Status, System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostSettingChange> Changes, string? Error);
```

#### `WindowsHostSettingsProvisioner`

Source: [src/CMakeWorkflow.Tooling/Environment/WindowsHostSettingsProvisioner.cs](../../src/CMakeWorkflow.Tooling/Environment/WindowsHostSettingsProvisioner.cs#L7)

```csharp
public static class WindowsHostSettingsProvisioner
{
    public const string SchemePath = "windows/power/active-scheme";
    public static System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostSettingChange> Plan(CMakeWorkflow.Tooling.Environment.HostRequirements requirements, CMakeWorkflow.Tooling.Environment.IHostSettingsBackend backend);
    public static void Apply(System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostSettingChange> changes, CMakeWorkflow.Tooling.Environment.IHostSettingsBackend backend, System.Threading.CancellationToken ct);
}
```

#### `WindowsPowerSettingsBackend`

Source: [src/CMakeWorkflow.Tooling/Environment/WindowsPowerSettingsBackend.cs](../../src/CMakeWorkflow.Tooling/Environment/WindowsPowerSettingsBackend.cs#L5)

```csharp
public sealed class WindowsPowerSettingsBackend : CMakeWorkflow.Tooling.Environment.IHostSettingsBackend
{
    public string? Read(string path);
    public void Write(string path, string value);
}
```

### Namespace `CMakeWorkflow.Tooling`

#### `EnvironmentCommand`

Source: [src/CMakeWorkflow.Tooling/EnvironmentCommand.cs](../../src/CMakeWorkflow.Tooling/EnvironmentCommand.cs#L7)

```csharp
public static class EnvironmentCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct);
}
```

#### `ToolingCommand`

Source: [src/CMakeWorkflow.Tooling/ToolingCommand.cs](../../src/CMakeWorkflow.Tooling/ToolingCommand.cs#L6)

```csharp
public static class ToolingCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct);
    public static CMakeWorkflow.Tooling.Tools.ToolResolutionPolicy ParsePolicy(string value);
}
```

### Namespace `CMakeWorkflow.Tooling.Toolchains`

#### `DeveloperEnvironmentRequest`

Source: [src/CMakeWorkflow.Tooling/Toolchains/DeveloperEnvironmentRequest.cs](../../src/CMakeWorkflow.Tooling/Toolchains/DeveloperEnvironmentRequest.cs#L5)

```csharp
public sealed record DeveloperEnvironmentRequest(string EnvironmentProfileId, string HostArchitecture = "x64", string TargetArchitecture = "x64", string? WindowsSdkVersion = null, string? ToolsetVersion = null);
```

#### `DeveloperEnvironmentSnapshot`

Source: [src/CMakeWorkflow.Tooling/Toolchains/DeveloperEnvironmentSnapshot.cs](../../src/CMakeWorkflow.Tooling/Toolchains/DeveloperEnvironmentSnapshot.cs#L6)

```csharp
public sealed record DeveloperEnvironmentSnapshot(int SchemaVersion, string EnvironmentProfileId, string HostArchitecture, string TargetArchitecture, string Fingerprint, System.Collections.Generic.Dictionary<string, string> VisibleVariables, System.Collections.Generic.List<string> Diagnostics);
```

#### `IWindowsDevelopmentProbe`

Source: [src/CMakeWorkflow.Tooling/Toolchains/IWindowsDevelopmentProbe.cs](../../src/CMakeWorkflow.Tooling/Toolchains/IWindowsDevelopmentProbe.cs#L6)

```csharp
public interface IWindowsDevelopmentProbe
{
    System.Threading.Tasks.Task<string?> MsvcToolsetAsync(System.Threading.CancellationToken ct);
    string? WindowsSdk();
    string? WindowsPerformanceRecorder();
}
```

#### `SystemWindowsDevelopmentProbe`

Source: [src/CMakeWorkflow.Tooling/Toolchains/SystemWindowsDevelopmentProbe.cs](../../src/CMakeWorkflow.Tooling/Toolchains/SystemWindowsDevelopmentProbe.cs#L8)

```csharp
public sealed class SystemWindowsDevelopmentProbe : CMakeWorkflow.Tooling.Toolchains.IWindowsDevelopmentProbe
{
    public System.Threading.Tasks.Task<string?> MsvcToolsetAsync(System.Threading.CancellationToken ct);
    public string? WindowsSdk();
    public string? WindowsPerformanceRecorder();
}
```

#### `ToolchainCandidate`

Source: [src/CMakeWorkflow.Tooling/Toolchains/ToolchainCandidate.cs](../../src/CMakeWorkflow.Tooling/Toolchains/ToolchainCandidate.cs#L7)

```csharp
public sealed record ToolchainCandidate(string Id, string Role, string Flavor, string Provider, string Path, string? Version = null, string? VisualStudioInstanceId = null, string? EnvironmentProfileId = null);
```

#### `ToolchainInventory`

Source: [src/CMakeWorkflow.Tooling/Toolchains/ToolchainInventory.cs](../../src/CMakeWorkflow.Tooling/Toolchains/ToolchainInventory.cs#L6)

```csharp
public sealed record ToolchainInventory(int SchemaVersion, string Platform, System.Collections.Generic.List<CMakeWorkflow.Tooling.Toolchains.VisualStudioInstance> VisualStudio, System.Collections.Generic.List<CMakeWorkflow.Tooling.Toolchains.ToolchainCandidate> Candidates, System.Collections.Generic.List<string> Diagnostics);
```

#### `ToolchainResolution`

Source: [src/CMakeWorkflow.Tooling/Toolchains/ToolchainResolution.cs](../../src/CMakeWorkflow.Tooling/Toolchains/ToolchainResolution.cs#L6)

```csharp
public sealed record ToolchainResolution(int SchemaVersion, string Status, CMakeWorkflow.Tooling.Toolchains.ToolchainCandidate? CMake, CMakeWorkflow.Tooling.Toolchains.ToolchainCandidate? Ninja, CMakeWorkflow.Tooling.Toolchains.ToolchainCandidate? Compiler, CMakeWorkflow.Tooling.Toolchains.ToolchainCandidate? Sdk, string? EnvironmentProfileId, System.Collections.Generic.List<string> Diagnostics);
```

#### `ToolchainSelection`

Source: [src/CMakeWorkflow.Tooling/Toolchains/ToolchainSelection.cs](../../src/CMakeWorkflow.Tooling/Toolchains/ToolchainSelection.cs#L7)

```csharp
public sealed record ToolchainSelection(string? CMakeCandidateId = null, string? NinjaCandidateId = null, string? CompilerCandidateId = null, string? SdkCandidateId = null, string? EnvironmentProfileId = null, string Generator = "Ninja");
```

#### `VisualStudioInstance`

Source: [src/CMakeWorkflow.Tooling/Toolchains/VisualStudioInstance.cs](../../src/CMakeWorkflow.Tooling/Toolchains/VisualStudioInstance.cs#L5)

```csharp
public sealed record VisualStudioInstance(string Id, string Name, string Version, string InstallationPath, string? DeveloperCommandPath);
```

#### `WindowsDevelopmentDoctor`

Source: [src/CMakeWorkflow.Tooling/Toolchains/WindowsDevelopmentDoctor.cs](../../src/CMakeWorkflow.Tooling/Toolchains/WindowsDevelopmentDoctor.cs#L7)

```csharp
public static class WindowsDevelopmentDoctor
{
    public static System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Environment.HostFinding>> InspectAsync(CMakeWorkflow.Tooling.Environment.HostRequirements requirements, CMakeWorkflow.Tooling.Toolchains.IWindowsDevelopmentProbe probe, System.Threading.CancellationToken ct);
}
```

#### `WindowsToolchains`

Source: [src/CMakeWorkflow.Tooling/Toolchains/WindowsToolchains.cs](../../src/CMakeWorkflow.Tooling/Toolchains/WindowsToolchains.cs#L12)

```csharp
public static class WindowsToolchains
{
    public static string CandidateId(string role, string path);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Toolchains.ToolchainInventory> DiscoverAsync(System.Threading.CancellationToken ct);
    public static CMakeWorkflow.Tooling.Toolchains.ToolchainResolution Resolve(CMakeWorkflow.Tooling.Toolchains.ToolchainInventory inventory, CMakeWorkflow.Tooling.Toolchains.ToolchainSelection selection);
    public static System.Collections.Generic.Dictionary<string, string> ParseVisibleEnvironment(string output);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Toolchains.DeveloperEnvironmentSnapshot> InspectEnvironmentAsync(CMakeWorkflow.Tooling.Toolchains.ToolchainInventory inventory, CMakeWorkflow.Tooling.Toolchains.DeveloperEnvironmentRequest request, System.Threading.CancellationToken ct);
}
```

### Namespace `CMakeWorkflow.Tooling.Tools`

#### `ICMakeInstaller`

Source: [src/CMakeWorkflow.Tooling/Tools/ICMakeInstaller.cs](../../src/CMakeWorkflow.Tooling/Tools/ICMakeInstaller.cs#L5)

```csharp
public interface ICMakeInstaller
{
    System.Threading.Tasks.Task InstallAsync(string installDirectory, System.Threading.CancellationToken ct);
}
```

#### `IToolingRuntime`

Source: [src/CMakeWorkflow.Tooling/Tools/IToolingRuntime.cs](../../src/CMakeWorkflow.Tooling/Tools/IToolingRuntime.cs#L5)

```csharp
public interface IToolingRuntime
{
    CMakeWorkflow.Tooling.Tools.ToolPlatform Platform { get; }
    bool IsAdministrator { get; }
    string? Resolve(string command, string installDirectory);
    System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Tools.ToolCommandResult> RunAsync(string executable, System.Collections.Generic.IReadOnlyList<string> arguments, System.TimeSpan timeout, System.Threading.CancellationToken ct);
}
```

#### `PackageManagerKind`

Source: [src/CMakeWorkflow.Tooling/Tools/PackageManagerKind.cs](../../src/CMakeWorkflow.Tooling/Tools/PackageManagerKind.cs#L5)

```csharp
public enum PackageManagerKind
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

#### `SystemToolingRuntime`

Source: [src/CMakeWorkflow.Tooling/Tools/SystemToolingRuntime.cs](../../src/CMakeWorkflow.Tooling/Tools/SystemToolingRuntime.cs#L8)

```csharp
public sealed class SystemToolingRuntime(string? workingDirectory = null) : CMakeWorkflow.Tooling.Tools.IToolingRuntime
{
    public CMakeWorkflow.Tooling.Tools.ToolPlatform Platform { get; }
    public bool IsAdministrator { get; }
    public string? Resolve(string command, string installDirectory);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Tools.ToolCommandResult> RunAsync(string executable, System.Collections.Generic.IReadOnlyList<string> arguments, System.TimeSpan timeout, System.Threading.CancellationToken ct);
}
```

#### `ToolCatalog`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolCatalog.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolCatalog.cs#L5)

```csharp
public static class ToolCatalog
{
    public static System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Tools.ToolProfile> AllProfiles { get; }
    public static CMakeWorkflow.Tooling.Tools.ToolDefinition GetTool(string id);
    public static System.Collections.Generic.IReadOnlyList<CMakeWorkflow.Tooling.Tools.ToolDefinition> ResolveProfiles(System.Collections.Generic.IEnumerable<string> profileIds, CMakeWorkflow.Tooling.Tools.ToolPlatform platform);
}
```

#### `ToolCommandResult`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolCommandResult.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolCommandResult.cs#L5)

```csharp
public sealed record ToolCommandResult(int ExitCode, string Output, string Error);
```

#### `ToolDefinition`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolDefinition.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolDefinition.cs#L5)

```csharp
public sealed record ToolDefinition(string Id, string DisplayName, string[] Commands, string[] ProbeArguments, System.Version? MinimumVersion, System.Collections.Generic.IReadOnlyDictionary<CMakeWorkflow.Tooling.Tools.PackageManagerKind, string[]> Packages, bool StandaloneCMake = false, string? ManualHint = null);
```

#### `ManagedEnvironmentLocks`

Source: [src/CMakeWorkflow.Tooling/Tools/ManagedEnvironmentLocks.cs](../../src/CMakeWorkflow.Tooling/Tools/ManagedEnvironmentLocks.cs)

```csharp
public static class ManagedEnvironmentLocks
{
    public static System.Threading.Tasks.Task VerifyAsync(string digest, System.Threading.CancellationToken ct);
}
```

#### `ManagedLinuxSdk`

Source: [src/CMakeWorkflow.Tooling/Tools/ManagedLinuxSdk.cs](../../src/CMakeWorkflow.Tooling/Tools/ManagedLinuxSdk.cs)

```csharp
public static class ManagedLinuxSdk
{
    public const string TargetTriple = "x86_64-unknown-linux-gnu";
    public const string Runtime = "glibc >= 2.31, libstdc++ (GCC 10 ABI), libgcc_s";
    public static void RequireHostAbi();
    public static string DriverFlags(string sysroot, string lld);
}
```

#### `ManagedToolRelease`

Source: [src/CMakeWorkflow.Tooling/Tools/ManagedToolRelease.cs](../../src/CMakeWorkflow.Tooling/Tools/ManagedToolRelease.cs)

```csharp
public sealed record ManagedToolRelease(string Id, string Version, string Platform, string Source, string Sha256, string TreeSha256, string? TarRoot);
```

#### `ToolPlatform`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolPlatform.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolPlatform.cs#L5)

```csharp
public enum ToolPlatform
{
    Linux = 0,
    MacOS = 1,
    Windows = 2,
}
```

#### `ToolProfile`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolProfile.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolProfile.cs#L5)

```csharp
public sealed record ToolProfile(string Id, string Description, string[] Tools);
```

#### `ToolResolutionPolicy`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolResolutionPolicy.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolResolutionPolicy.cs)

```csharp
public enum ToolResolutionPolicy
{
    AllowSystem = 0,
    ManagedOnly = 1,
}
```

#### `ToolStatus`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolStatus.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolStatus.cs#L5)

```csharp
public sealed record ToolStatus(string Id, string DisplayName, bool Installed, string? Command, string? Version, string? MinimumVersion, string? Diagnostic)
{
    public string? Resolution { get; init; }
    public string? Origin { get; init; }
    public string? Sha256 { get; init; }
    public string? SystemResolution { get; init; }
    public string? SystemVersion { get; init; }
}
```

#### `ToolingExecutionProgress`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingExecutionProgress.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingExecutionProgress.cs#L5)

```csharp
public sealed record ToolingExecutionProgress(string Tool, string Stage, string? Message);
```

#### `ToolingJson`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingJson.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingJson.cs#L5)

```csharp
public class ToolingJson : System.Text.Json.Serialization.JsonSerializerContext
{
}
```

#### `ToolingPlan`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingPlan.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingPlan.cs#L6)

```csharp
public sealed record ToolingPlan(int SchemaVersion, CMakeWorkflow.Tooling.Tools.ToolPlatform Platform, string[] Profiles, string InstallDirectory, CMakeWorkflow.Tooling.Tools.PackageManagerKind PackageManager, bool Ready, System.Collections.Generic.List<CMakeWorkflow.Tooling.Tools.ToolStatus> Tools, System.Collections.Generic.List<CMakeWorkflow.Tooling.Tools.ToolingStep> Steps)
{
    public CMakeWorkflow.Tooling.Tools.ToolResolutionPolicy? ResolutionPolicy { get; init; }
}
```

#### `ToolingPlanApproval`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingPlanApproval.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingPlanApproval.cs)

```csharp
public static class ToolingPlanApproval
{
    public static string Compute(CMakeWorkflow.Tooling.Tools.ToolingPlan plan);
}
```

#### `ToolingProfileList`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingProfileList.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingProfileList.cs#L6)

```csharp
public sealed record ToolingProfileList(int SchemaVersion, System.Collections.Generic.List<CMakeWorkflow.Tooling.Tools.ToolingProfileView> Profiles);
```

#### `ToolingProfileView`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingProfileView.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingProfileView.cs#L5)

```csharp
public sealed record ToolingProfileView(string Id, string Description, string[] Tools);
```

#### `ToolingResult`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingResult.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingResult.cs#L5)

```csharp
public sealed record ToolingResult(int SchemaVersion, bool Success, string[] Ready, string[] Failed, string[] Diagnostics);
```

#### `ToolingService`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingService.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingService.cs#L7)

```csharp
public sealed class ToolingService(CMakeWorkflow.Tooling.Tools.IToolingRuntime runtime, CMakeWorkflow.Tooling.Tools.ICMakeInstaller installer)
{
    public CMakeWorkflow.Tooling.Provisioning.ProvisioningEngine CreateProvisioningEngine(System.Collections.Generic.IEnumerable<CMakeWorkflow.Tooling.Provisioning.IProvisioningProvider>? providers = null, System.Collections.Generic.IEnumerable<CMakeWorkflow.Tooling.Provisioning.ProvisioningCandidate>? catalog = null, CMakeWorkflow.Tooling.Tools.PackageManagerKind manager = CMakeWorkflow.Tooling.Tools.PackageManagerKind.Auto, string? resourceDirectory = null);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Tools.ToolingPlan> PlanAsync(System.Collections.Generic.IReadOnlyList<string> requestedProfiles, CMakeWorkflow.Tooling.Tools.PackageManagerKind requestedManager, bool allowFallback, string? installDirectory, System.Threading.CancellationToken ct, System.Func<CMakeWorkflow.Tooling.Tools.ToolStatus, System.Threading.Tasks.Task>? onTool = null, CMakeWorkflow.Tooling.Tools.ToolResolutionPolicy? resolutionPolicy = null);
    public System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Tools.ToolingResult> ExecuteAsync(CMakeWorkflow.Tooling.Tools.ToolingPlan plan, System.Threading.CancellationToken ct, System.Func<CMakeWorkflow.Tooling.Tools.ToolingExecutionProgress, System.Threading.Tasks.Task>? onProgress = null);
    public static System.Version? ExtractVersion(string text);
    public CMakeWorkflow.Tooling.Tools.PackageManagerKind DetectAutoManager(string directory);
    public static (string Executable, string[] Arguments) InstallCommand(CMakeWorkflow.Tooling.Tools.PackageManagerKind manager, string[] packages);
}
```

#### `ToolingStep`

Source: [src/CMakeWorkflow.Tooling/Tools/ToolingStep.cs](../../src/CMakeWorkflow.Tooling/Tools/ToolingStep.cs#L5)

```csharp
public sealed record ToolingStep(string Tool, string Method, string? Executable, string[] Arguments, string? Source, string? Diagnostic)
{
    public CMakeWorkflow.Tooling.Tools.ManagedToolRelease? Release { get; init; }
}
```

#### `ManagedVcpkgInstallation`

Source: [src/CMakeWorkflow.Tooling/Tools/VcpkgProjects.cs](../../src/CMakeWorkflow.Tooling/Tools/VcpkgProjects.cs)

```csharp
public sealed record ManagedVcpkgInstallation(string ManifestRoot, string InstalledDirectory, string VcpkgToolchain, string ChainloadToolchain, string Triplet, string PackageTreeSha256)
{
    public string? DownloadTreeSha256 { get; init; }
}
```

#### `VcpkgProjects`

Source: [src/CMakeWorkflow.Tooling/Tools/VcpkgProjects.cs](../../src/CMakeWorkflow.Tooling/Tools/VcpkgProjects.cs)

```csharp
public static class VcpkgProjects
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.Tooling.Tools.ManagedVcpkgInstallation> ResolveAsync(string digest, System.Threading.CancellationToken ct);
}
```

#### `VerifiedCMakeInstaller`

Source: [src/CMakeWorkflow.Tooling/Tools/VerifiedCMakeInstaller.cs](../../src/CMakeWorkflow.Tooling/Tools/VerifiedCMakeInstaller.cs#L11)

```csharp
public sealed class VerifiedCMakeInstaller(System.Net.Http.HttpClient? client = null) : CMakeWorkflow.Tooling.Tools.ICMakeInstaller
{
    public System.Threading.Tasks.Task InstallAsync(string installDirectory, System.Threading.CancellationToken ct);
    public static System.Net.Http.HttpClient CreateDownloadClient();
}
```

## CMakeWorkflow.Campaigns

### Namespace `CMakeWorkflow.Campaigns`

#### `CampaignCommand`

Source: [src/CMakeWorkflow.Campaigns/CampaignCommand.cs](../../src/CMakeWorkflow.Campaigns/CampaignCommand.cs#L10)

```csharp
public static class CampaignCommand
{
    public static System.Threading.Tasks.Task<int> ExecuteAsync(string[] args, System.Threading.CancellationToken ct);
}
```

#### `CampaignService`

Source: [src/CMakeWorkflow.Campaigns/CampaignService.cs](../../src/CMakeWorkflow.Campaigns/CampaignService.cs#L9)

```csharp
public static class CampaignService
{
    public static System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.CampaignRecoveryStatus> InspectAsync(CMakeWorkflow.Contracts.Workflows.CampaignRecoveryRequest request, System.Threading.CancellationToken ct, System.Action<string>? pathGuard = null);
    public static System.Threading.Tasks.Task<CMakeWorkflow.Contracts.Workflows.CampaignRecoveryStatus> ResumeAsync(CMakeWorkflow.Contracts.Workflows.CampaignRecoveryRequest request, System.Threading.CancellationToken ct, System.Action<string>? pathGuard = null);
    public static System.Threading.Tasks.Task<int> MutationAsync(CMakeWorkflow.Campaigns.Mutation.MutationOptions request, System.Threading.CancellationToken ct, System.Action<string>? pathGuard = null);
    public static System.Threading.Tasks.Task<int> WeakMemoryAsync(CMakeWorkflow.Campaigns.WeakMemory.WeakMemoryOptions request, System.Threading.CancellationToken ct, System.Action<string>? pathGuard = null);
    public static System.Threading.Tasks.Task<int> FuzzSeedAsync(CMakeWorkflow.Campaigns.FuzzCorpus.FuzzSeedOptions request, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task<int> FuzzRunAsync(CMakeWorkflow.Campaigns.FuzzCorpus.FuzzRunOptions request, System.Threading.CancellationToken ct, System.Action<string>? onRunDirectory = null, System.Action<string>? pathGuard = null);
    public static System.Threading.Tasks.Task<int> FuzzTriageAsync(CMakeWorkflow.Campaigns.FuzzCorpus.FuzzTriageOptions request, System.Threading.CancellationToken ct, System.Action<string>? pathGuard = null);
    public static System.Threading.Tasks.Task<int> FuzzMergeAsync(CMakeWorkflow.Campaigns.FuzzCorpus.FuzzMergeOptions request, System.Threading.CancellationToken ct, System.Action<string>? pathGuard = null);
}
```

### Namespace `CMakeWorkflow.Campaigns.FuzzCorpus`

#### `FuzzMergeOptions`

Source: [src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzMergeOptions.cs](../../src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzMergeOptions.cs#L3)

```csharp
public sealed record FuzzMergeOptions(string RunDirectory, string? OutputDirectory = null, bool Coverage = false);
```

#### `FuzzRunCampaign`

Source: [src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzRunCampaign.cs](../../src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzRunCampaign.cs#L8)

```csharp
public static class FuzzRunCampaign
{
    public static System.Threading.Tasks.Task<int> RunAsync(CMakeWorkflow.Campaigns.FuzzCorpus.FuzzRunOptions options, System.Threading.CancellationToken ct, System.Action<string>? onRunDirectory = null, System.Action<string>? pathGuard = null);
    public static System.Threading.Tasks.Task<int> TriageAsync(string runDirectory, System.Threading.CancellationToken ct, System.Action<string>? pathGuard = null);
    public static System.Threading.Tasks.Task<int> MergeAsync(string runDirectory, string? outputDirectory, System.Threading.CancellationToken ct);
    public static System.Threading.Tasks.Task<int> MergeAsync(string runDirectory, string? outputDirectory, bool coverage, System.Threading.CancellationToken ct, System.Action<string>? pathGuard = null);
}
```

#### `FuzzRunOptions`

Source: [src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzRunOptions.cs](../../src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzRunOptions.cs#L3)

```csharp
public sealed record FuzzRunOptions(string BuildDirectory, string Layer, string? Backend, string? CorpusDirectory, string ResultsDirectory, string? Configuration, int DurationSeconds, int InputTimeoutSeconds, int MaxLength, bool ReplayOnly);
```

#### `FuzzRunReport`

Source: [src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzRunReport.cs](../../src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzRunReport.cs#L3)

```csharp
public sealed class FuzzRunReport
{
    public int SchemaVersion { get; set; }
    public string Layer { get; set; }
    public string Backend { get; set; }
    public string BuildDirectory { get; set; }
    public string Target { get; set; }
    public string Executable { get; set; }
    public string ExecutableSha256 { get; set; }
    public string SourceCorpus { get; set; }
    public System.DateTimeOffset StartedAt { get; set; }
    public System.DateTimeOffset FinishedAt { get; set; }
    public int InitialInputs { get; set; }
    public int FinalInputs { get; set; }
    public int ReplayedInputs { get; set; }
    public System.Collections.Generic.List<string> FailedInputs { get; set; }
    public System.Collections.Generic.List<string> NewInputs { get; set; }
    public System.Collections.Generic.List<string> CrashArtifacts { get; set; }
    public System.Collections.Generic.Dictionary<string, string> ArtifactSha256 { get; set; }
    public bool ReplayOnly { get; set; }
    public string ReplayMechanism { get; set; }
    public int DurationSeconds { get; set; }
    public int InputTimeoutSeconds { get; set; }
    public int MaxLength { get; set; }
    public System.Collections.Generic.List<string> BuildArguments { get; set; }
    public string? CampaignTool { get; set; }
    public System.Collections.Generic.List<string> CampaignArguments { get; set; }
    public int? CampaignExitCode { get; set; }
    public bool CampaignTimedOut { get; set; }
    public bool InfrastructureError { get; set; }
    public string Status { get; set; }
    public string? Error { get; set; }
}
```

#### `FuzzSeedCampaign`

Source: [src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzSeedCampaign.cs](../../src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzSeedCampaign.cs#L6)

```csharp
public static class FuzzSeedCampaign
{
    public static System.Threading.Tasks.Task<int> RunAsync(string layer, string outputRoot, System.Threading.CancellationToken ct);
}
```

#### `FuzzSeedOptions`

Source: [src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzSeedOptions.cs](../../src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzSeedOptions.cs#L3)

```csharp
public sealed record FuzzSeedOptions(string Layer, string OutputDirectory);
```

#### `FuzzTriageOptions`

Source: [src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzTriageOptions.cs](../../src/CMakeWorkflow.Campaigns/FuzzCorpus/FuzzTriageOptions.cs#L3)

```csharp
public sealed record FuzzTriageOptions(string RunDirectory);
```

### Namespace `CMakeWorkflow.Campaigns.Mutation`

#### `MutationCampaign`

Source: [src/CMakeWorkflow.Campaigns/Mutation/MutationCampaign.cs](../../src/CMakeWorkflow.Campaigns/Mutation/MutationCampaign.cs#L9)

```csharp
public static class MutationCampaign
{
    public static System.Threading.Tasks.Task<int> RunAsync(string sourceRoot, string suite, string compiler, string seed, int cases, int steps, int timeoutSeconds, string reportPath, System.Threading.CancellationToken ct);
}
```

#### `MutationOptions`

Source: [src/CMakeWorkflow.Campaigns/Mutation/MutationOptions.cs](../../src/CMakeWorkflow.Campaigns/Mutation/MutationOptions.cs#L4)

```csharp
public sealed record MutationOptions(string SourceDirectory, string Suite = "all", string Compiler = "c++", string Seed = "496833221358", int Cases = 48, int Steps = 48, int TimeoutSeconds = 30, string? ReportPath = null);
```

#### `QueueMutationCampaign`

Source: [src/CMakeWorkflow.Campaigns/Mutation/QueueMutationCampaign.cs](../../src/CMakeWorkflow.Campaigns/Mutation/QueueMutationCampaign.cs#L7)

```csharp
public static class QueueMutationCampaign
{
    public static System.Threading.Tasks.Task<int> RunAsync(string sourceRoot, string compiler, string seed, int cases, int steps, int timeoutSeconds, string reportPath, System.Threading.CancellationToken ct);
}
```

### Namespace `CMakeWorkflow.Campaigns.WeakMemory`

#### `WeakMemoryCampaign`

Source: [src/CMakeWorkflow.Campaigns/WeakMemory/WeakMemoryCampaign.cs](../../src/CMakeWorkflow.Campaigns/WeakMemory/WeakMemoryCampaign.cs#L8)

```csharp
public static class WeakMemoryCampaign
{
    public static System.Threading.Tasks.Task<int> RunAsync(string sourceRoot, string protocol, string relacyRoot, string compiler, int timeoutSeconds, string reportPath, string? mutant, System.Threading.CancellationToken ct);
}
```

#### `WeakMemoryOptions`

Source: [src/CMakeWorkflow.Campaigns/WeakMemory/WeakMemoryOptions.cs](../../src/CMakeWorkflow.Campaigns/WeakMemory/WeakMemoryOptions.cs#L3)

```csharp
public sealed record WeakMemoryOptions(string SourceDirectory, string Protocol, string RelacyDirectory, string Compiler = "c++", int TimeoutSeconds = 60, string? ReportPath = null, string? Mutant = null);
```

## CMakeWorkflow.Sources

### Namespace `CMakeWorkflow.Sources`

#### `GitSourceSelector`

Source: [src/CMakeWorkflow.Sources/GitSourceSelector.cs](../../src/CMakeWorkflow.Sources/GitSourceSelector.cs#L14)

```csharp
public sealed class GitSourceSelector(string gitExecutable = "git")
{
    public System.Threading.Tasks.Task<GitSourceSelection> SelectAsync(string sourceRoot, bool includeUntracked = false, System.Threading.CancellationToken ct = default);
}
```

#### `SnapshotFile`

Source: [SnapshotEvidence.cs](../../src/CMakeWorkflow.Sources/SnapshotEvidence.cs).

```csharp
public sealed record SnapshotFile(string Path, string Sha256, long Size)
{
    public bool Executable { get; init; }
    public static bool IsExecutable(string path);
    public void ApplyMode(string path);
}
```

#### `ISourceSnapshotStore`

Source: [src/CMakeWorkflow.Sources/SnapshotModels.cs](../../src/CMakeWorkflow.Sources/SnapshotModels.cs#L9)

```csharp
public interface ISourceSnapshotStore
{
    System.Threading.Tasks.Task<string> CaptureAsync(string sourceRoot, System.Collections.Generic.IReadOnlyCollection<string> relativeFiles, System.Threading.CancellationToken ct = default);
    System.Threading.Tasks.Task<SnapshotManifest> InspectAsync(string snapshotId, System.Threading.CancellationToken ct = default);
    System.Threading.Tasks.Task MaterializeAsync(string snapshotId, string destination, System.Threading.CancellationToken ct = default);
}
```

#### `LoreSnapshotStore`

Source: [src/CMakeWorkflow.Sources/LoreSnapshotStore.cs](../../src/CMakeWorkflow.Sources/LoreSnapshotStore.cs#L20)

```csharp
public sealed class LoreSnapshotStore(string storeRoot) : ISourceSnapshotStore
{
    public System.Threading.Tasks.Task<string> CaptureAsync(string sourceRoot, System.Collections.Generic.IReadOnlyCollection<string> relativeFiles, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<SnapshotManifest> InspectAsync(string snapshotId, System.Threading.CancellationToken ct = default);
    public System.Threading.Tasks.Task<SnapshotManifest> VerifyAsync(string snapshotId, System.Threading.CancellationToken ct);
    public System.Threading.Tasks.Task MaterializeAsync(string snapshotId, string destination, System.Threading.CancellationToken ct = default);
}
```

#### `SourceCaptureService`

Source: [src/CMakeWorkflow.Sources/SourceCaptureService.cs](../../src/CMakeWorkflow.Sources/SourceCaptureService.cs#L6)

```csharp
public sealed class SourceCaptureService(ISourceSnapshotStore store, GitSourceSelector selector)
{
    public System.Threading.Tasks.Task<GitSourceCapture> CaptureGitAsync(string sourceRoot, bool includeUntracked = false, System.Threading.CancellationToken ct = default);
}
```

## CMakeWorkflow

This executable has no source-declared public CLR types. Integrate through its documented CLI commands or the Host
wire protocol; the entry point and command handlers are internal implementation.

## Ecosystem provider APIs

| Project | Public composition surface |
| --- | --- |
| [CMakeWorkflow.Ecosystems](../../src/CMakeWorkflow.Ecosystems) | `EcosystemId`, `EcosystemCapabilities`, `EcosystemDiagnostic`, `EcosystemProjectId`, `EcosystemProject`, and `EcosystemDiscovery` describe source identity and results. `IEcosystemProvider.Discover`, `IEcosystemInspector<TInspection>.InspectAsync`, `EcosystemProviders.Discover` and `EcosystemWorkspace` supply registration, metadata reads, and source scope. |
| [CMakeWorkflow.CMake.ProjectModel](../../src/CMakeWorkflow.CMake.ProjectModel) | `CMakeEcosystemProvider` advertises CMake source discovery and the availability of existing CMake inspection, provisioning and execution. |
| [CMakeWorkflow.DotNet.ProjectModel](../../src/CMakeWorkflow.DotNet.ProjectModel) | `DotNetEcosystemProvider` supplies file-level discovery and SDK-bound MSBuild project inspection. `IEcosystemMultiProjectProvider` lets discovery report multiple project files in the same directory. |
| [CMakeWorkflow.DotNet.Tooling](../../src/CMakeWorkflow.DotNet.Tooling) | `DotNetToolchainService` resolves, provisions and verifies SDK locks through the shared managed store. `DotNetToolchainInstallation` provides the verified executable and environment bindings. `DotNetSdkInventory.ReadAsync` reports file-based installed workload records, workload manifests and set files, and installed targeting, runtime and host packs from the verified SDK tree. |
| [CMakeWorkflow.DotNet.MSBuildWorker](../../src/CMakeWorkflow.DotNet.MSBuildWorker) | Framework-dependent process using the selected SDK's MSBuild assemblies. |
| [CMakeWorkflow.Node.ProjectModel](../../src/CMakeWorkflow.Node.ProjectModel) | `NodeEcosystemProvider` exposes typed `NodeInspection`, `NodePackage` and `NodePackageManifest`. `NodeDependency`, `NodeDependencyEdge`, `NodeDependencyKind`, `NodeDependencyBinding` and `NodePackageGraph` describe declarations and cycles. `NodeModuleKind`, `NodeModuleMapping`, `NodeModuleMappingEntry`, `NodeModuleMappingKind` and `NodeNamedValue` describe package metadata. `NodeLockfile` and `NodeLockfileKind` describe lockfile evidence. `TypeScriptConfiguration` and `TypeScriptCompilerOptions` describe TypeScript metadata. `NodePackageManager`, `NodePackageManagerDeclaration`, `NodeToolchainRequirements`, `NodeToolchainSelection`, `NodeVersionKind`, `NodeVersionRequirement` and `NodeVersions` expose requirements and semantic version matching. |
| [CMakeWorkflow.Node.Tooling](../../src/CMakeWorkflow.Node.Tooling) | `NodeToolchainService.ResolveAsync`, `ProvisionAsync` and `VerifyAsync` return `NodeToolchainResolution` or `NodeToolchainInstallation`. `NodeRuntimeDistribution`, `NodeManagerDistribution` and `NodeManagerFlavor` identify admitted distributions. `NodeEnvironmentBinding.CreateStartInfo` creates a direct, isolated invocation using pinned paths. |

See [ADR 0029](../adr/0029-ecosystem-providers.md) for composition, persistence, and compatibility decisions.

## Docker preview

DockerProcessContract validates admission. DockerProcessAdapter, ComposeAdapter and DockerCapture prepare supervised launches and project evidence inside the Host. See [ADR 0031](../adr/0031-docker-process-provider.md).

DockerResourceIdentity verifies creation evidence for container and network consumers and resolves inventory selectors from the prior dispatch ledger.

EngineHttp implements IDockerEngineBackend. DockerHttpExecution runs after process dispatch authorization. ComposeAdapter implements IComposeBackend for the official CLI. DockerMaintenance and ComposeOwnership observe resources and reconcile explicit intents using the existing operation lease. DurableAcceptanceStore.Docker stores and conditionally updates those intents.

EngineHttp also implements IEngineImages and IEngineStreams. Build uses a bounded staged archive and pull uses an optional Host registry binding. Both return evidence via ImageInspect. DockerResourceIdentity resolves volume creation output through the same digest and workspace checks as container and network IDs. ComposeOwnership.Matches restricts automatic cleanup to standard Compose member names and labels.

NativeDockerOperation encodes typed Cap’n Proto ProcessInput v2; NativeProcessInput retains read-only legacy v1 verification. DockerManifestSession stages a canonical binary source for typed SDK preparation. ComposeWorkerAdapter implements IComposeBackend for one-shot Cap’n Proto protocol v2. The Host checks the configured executable digest and DockerCapture validates the typed response before ComposeOwnership acknowledges startup. src/ComposeWorker is a separately built Go module and uses the official Compose project loader.

The Compose SDK worker accepts build, pull, logs, service job and explicitly authorized down. Job and up use the same durable intent table. SSH.NET provisioning includes the optional worker in the approved release. RemoteCommand stages a typed local graph via WorkflowService.PrepareDockerAsync and reads cleanup through the existing operation overview. EngineHttp supports a Host-configured private root and mutual TLS identity.
