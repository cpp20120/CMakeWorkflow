using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Contracts.History;
using System.Text.Json;
using CMakeWorkflow.Client.Campaigns;
using CMakeWorkflow.Client.History;
using CMakeWorkflow.Client.Profiling;
using CMakeWorkflow.Client.Provisioning;
using CMakeWorkflow.Client.Recipes;
using CMakeWorkflow.Client.Toolchains;
using CMakeWorkflow.Client.Workflows;
using PolyType;
using StreamJsonRpc;

namespace CMakeWorkflow.Client.Protocol;

/// <summary>Closed source-generated RPC shape shared by connection service facades.</summary>
/// <remarks>
/// CancellationToken arguments are RPC cancellation metadata, never serialized DTO members.
/// Durable start/cancel/resume mutations can commit before an RPC is canceled; operation tokens belong to the Host coordinator.
/// Request-scoped campaign/replay methods have connection/request lifetime instead.
/// </remarks>
[JsonRpcContract, GenerateShape(IncludeMethods = MethodShapeFlags.PublicInstance)]
internal partial interface IClientRpc
{
    [JsonRpcMethod("host/status")]
    Task<HostDaemonStatus> HostStatusAsync(HostStatusRequest request, CancellationToken ct);

    [JsonRpcMethod("experiment/dependencies")]
    Task<ExperimentDependencyResult> ExperimentDependenciesAsync(ExperimentDependencyRequest request,
        CancellationToken ct);

    [JsonRpcMethod("experiment/resources")]
    Task<ExperimentHostResources> GetExperimentResourcesAsync(ExperimentResourceRequest request, CancellationToken ct);

    [JsonRpcMethod("experiment/sourceChunk")]
    Task<long> WriteExperimentSourceChunkAsync(ExperimentSourceChunk request, CancellationToken ct);

    [JsonRpcMethod("experiment/stage")]
    Task<ExperimentStageReceipt> StageExperimentAsync(ExperimentStageRequest request, CancellationToken ct);

    [JsonRpcMethod("tooling/doctor")]
    Task<HostToolingPlan> DoctorAsync(HostDoctorOptions request, CancellationToken ct);

    [JsonRpcMethod("tooling/planFix")]
    Task<HostFixPlan> PlanFixAsync(HostPlanFixOptions request, CancellationToken ct);

    [JsonRpcMethod("tooling/applyFix")]
    Task<HostFixResult> ApplyFixAsync(HostApplyFixOptions request, CancellationToken ct);

    [JsonRpcMethod("initialize")]
    Task<HostIdentity> InitializeAsync(InitRequest request, CancellationToken ct);

    [JsonRpcMethod("toolchains/discover")]
    Task<ToolchainInventory> ToolchainsDiscoverAsync(ToolchainDiscoverRequest request, CancellationToken ct);

    [JsonRpcMethod("toolchains/resolve")]
    Task<ToolchainResolution> ToolchainsResolveAsync(ToolchainResolveRequest request, CancellationToken ct);

    [JsonRpcMethod("toolchains/inspectEnvironment")]
    Task<DeveloperEnvironmentSnapshot> ToolchainsInspectEnvironmentAsync(ToolchainInspectEnvironmentRequest request,
        CancellationToken ct);

    [JsonRpcMethod("profile/prepare")]
    Task<PreparedWorkflow> ProfilePrepareAsync(PrepareProfileOptions request, CancellationToken ct);

    [JsonRpcMethod("benchmark/prepare")]
    Task<PreparedBenchmark> BenchmarkPrepareAsync(PrepareBenchmarkOptions request, CancellationToken ct);

    [JsonRpcMethod("profileRecipe/prepare")]
    Task<PreparedRecipe> ProfileRecipePrepareAsync(PrepareProfileRecipeOptions request, CancellationToken ct);

    [JsonRpcMethod("testMatrix/prepare")]
    Task<PreparedRecipe> TestMatrixPrepareAsync(PrepareTestMatrixOptions request, CancellationToken ct);

    [JsonRpcMethod("buildMatrix/prepare")]
    Task<PreparedRecipe> BuildMatrixPrepareAsync(PrepareBuildMatrixOptions request, CancellationToken ct);

    [JsonRpcMethod("benchmarkMatrix/prepare")]
    Task<PreparedRecipe> BenchmarkMatrixPrepareAsync(PrepareBenchmarkMatrixOptions request, CancellationToken ct);

    [JsonRpcMethod("profile/analyze")]
    Task<AnalyzedProfile> ProfileAnalyzeAsync(AnalyzeProfileOptions request, CancellationToken ct);

    [JsonRpcMethod("profile/renderHistorical")]
    Task<RenderedHistoricalProfile> HistoricalProfileRenderAsync(RenderHistoricalProfileOptions request,
        CancellationToken ct);

    [JsonRpcMethod("profileReplay/prepare")]
    Task<PreparedWorkflow> ProfileReplayPrepareAsync(PrepareReplayProfileOptions request, CancellationToken ct);

    [JsonRpcMethod("profile/replay")]
    Task<ReplayProfileResult> ProfileReplayAsync(ReplayProfileOptions request, CancellationToken ct);

    [JsonRpcMethod("context/inspect")]
    Task<BuildContextObservation> InspectContextAsync(ContextInspectRequest request, CancellationToken ct);

    [JsonRpcMethod("target/resolve")]
    Task<TargetResolution> ResolveTargetAsync(TargetResolveRequest request, CancellationToken ct);

    [JsonRpcMethod("target/prepare")]
    Task<PreparedWorkflow> TargetPrepareAsync(PrepareTargetOptions request, CancellationToken ct);

    [JsonRpcMethod("dagflow/mutation/run")]
    Task<CampaignResult> CampaignMutationAsync(MutationCampaignOptions request, CancellationToken ct);

    [JsonRpcMethod("dagflow/weakMemory/run")]
    Task<CampaignResult> CampaignWeakMemoryAsync(WeakMemoryCampaignOptions request, CancellationToken ct);

    [JsonRpcMethod("dagflow/fuzz/seed")]
    Task<CampaignResult> CampaignFuzzSeedAsync(FuzzSeedCampaignOptions request, CancellationToken ct);

    [JsonRpcMethod("dagflow/fuzz/run")]
    Task<CampaignResult> CampaignFuzzRunAsync(FuzzRunCampaignOptions request, CancellationToken ct);

    [JsonRpcMethod("dagflow/recovery/inspect")]
    Task<CampaignRecoveryStatus> CampaignInspectAsync(CampaignRecoveryRequest request, CancellationToken ct);

    [JsonRpcMethod("dagflow/recovery/resume")]
    Task<CampaignRecoveryStatus> CampaignResumeAsync(CampaignRecoveryRequest request, CancellationToken ct);

    [JsonRpcMethod("dagflow/fuzz/triage")]
    Task<CampaignResult> CampaignFuzzTriageAsync(FuzzTriageCampaignOptions request, CancellationToken ct);

    [JsonRpcMethod("dagflow/fuzz/merge")]
    Task<CampaignResult> CampaignFuzzMergeAsync(FuzzMergeCampaignOptions request, CancellationToken ct);

    [JsonRpcMethod("history/runsPage")]
    Task<HistoryRunPage> HistoryRunsPageAsync(HistoryRunsPageQuery request, CancellationToken ct);

    [JsonRpcMethod("history/runs")]
    Task<List<HistoryRun>> HistoryRunsAsync(HistoryRunsQuery request, CancellationToken ct);

    [JsonRpcMethod("history/show")]
    Task<HistoryDetail> HistoryShowAsync(HistoryShowQuery request, CancellationToken ct);

    [JsonRpcMethod("history/metrics")]
    Task<List<HistoryMeasurement>> HistoryMetricsAsync(HistoryMetricsQuery request, CancellationToken ct);

    [JsonRpcMethod("history/query")]
    Task<List<HistoryMeasurement>> HistoryQueryAsync(HistoryMetricsQuery request, CancellationToken ct);

    [JsonRpcMethod("history/compare")]
    Task<List<HistoryDifference>> HistoryCompareAsync(HistoryCompareQuery request, CancellationToken ct);

    [JsonRpcMethod("history/detect")]
    Task<HistoryDetectionReport> HistoryDetectAsync(HistoryDetectQuery request, CancellationToken ct);

    [JsonRpcMethod("history/operationRuns")]
    Task<OperationHistoryRuns> HistoryOperationRunsAsync(OpIdRequest request, CancellationToken ct);

    [JsonRpcMethod("history/indexStatus")]
    Task<HistoryIndexStatus> HistoryIndexStatusAsync(OpIdRequest request, CancellationToken ct);

    [JsonRpcMethod("history/retryIndex")]
    Task<HistoryIndexStatus> HistoryRetryIndexAsync(OpIdRequest request, CancellationToken ct);

    [JsonRpcMethod("history/import")]
    Task<ImportHistoryResult> HistoryImportAsync(ImportHistoryOptions request, CancellationToken ct);

    [JsonRpcMethod("node/inspect")]
    Task<NodeProjectInspection> InspectNodeProjectsAsync(NodeProjectQuery request, CancellationToken ct);

    [JsonRpcMethod("dotnet/inspect")]
    Task<DotNetProjectInspection> InspectDotNetProjectsAsync(DotNetProjectQuery request, CancellationToken ct);

    [JsonRpcMethod("execution/report")]
    Task<JsonElement> ExecutionReportAsync(OpIdRequest request, CancellationToken ct);

    [JsonRpcMethod("execution/start")]
    Task<OperationSnapshot> ExecutionStartAsync(ExecutionStartOptions request, CancellationToken ct);

    [JsonRpcMethod("workflow/start")]
    Task<OperationSnapshot> StartAsync(StartWorkflowOptions request, CancellationToken ct);

    [JsonRpcMethod("workflow/prepareBinaryManifest")]
    Task<WorkflowManifestPreparationReceipt?> PrepareBinaryManifestAsync(WorkflowManifestPreparation request,
        CancellationToken ct);

    [JsonRpcMethod("workflow/prepareDocker")]
    Task<WorkflowManifestPreparationReceipt> PrepareDockerAsync(DockerWorkflowPreparation request,
        CancellationToken ct);

    [JsonRpcMethod("workflow/prepareManifest")]
    Task<WorkflowManifestPreparationReceipt> PrepareManifestAsync(WorkflowManifestPreparation request,
        CancellationToken ct);

    [JsonRpcMethod("workflow/preflight")]
    Task<WorkflowPreflightResult> PreflightAsync(WorkflowPreflightOptions request, CancellationToken ct);

    [JsonRpcMethod("workflow/plan")]
    Task<JsonElement> PlanAsync(PlanRequest request, CancellationToken ct);

    [JsonRpcMethod("operations/list")]
    Task<OperationPage> ListOperationsAsync(OperationQuery request, CancellationToken ct);

    [JsonRpcMethod("operations/overview")]
    Task<OperationOverview> OverviewAsync(OpIdRequest request, CancellationToken ct);

    [JsonRpcMethod("operations/get")]
    Task<OperationSnapshot> GetAsync(OpIdRequest request, CancellationToken ct);

    [JsonRpcMethod("operations/report")]
    Task<OperationReportSnapshot> ReportAsync(OpIdRequest request, CancellationToken ct);

    [JsonRpcMethod("operations/artifacts/list")]
    Task<OperationArtifactList> ArtifactsAsync(OperationArtifactListRequest request, CancellationToken ct);

    [JsonRpcMethod("operations/artifacts/readChunk")]
    Task<OperationArtifactChunk> ReadArtifactAsync(OperationArtifactChunkRequest request, CancellationToken ct);

    [JsonRpcMethod("operations/find")]
    Task<OperationSnapshot> FindAsync(FindRequest request, CancellationToken ct);

    [JsonRpcMethod("operations/cancel")]
    Task<CancellationReceipt> CancelAsync(CancelRequest request, CancellationToken ct);

    [JsonRpcMethod("operations/events")]
    Task<EventPage> EventsAsync(EventsRequest request, CancellationToken ct);

    [JsonRpcMethod("workflow/recoveryInspect")]
    Task<RecoverySnapshot> InspectAsync(OpIdRequest request, CancellationToken ct);

    [JsonRpcMethod("workflow/reconcile")]
    Task<RecoverySnapshot> ReconcileAsync(ReconcileRequest request, CancellationToken ct);

    [JsonRpcMethod("workflow/resume")]
    Task<RecoverySnapshot> AdmitResumeAsync(ResumeRequest request, CancellationToken ct);

    [JsonRpcMethod("workflow/resumeExecute")]
    Task<RecoverySnapshot> ExecuteResumeAsync(ResumeRequest request, CancellationToken ct);
}