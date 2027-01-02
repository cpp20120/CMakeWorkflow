using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Client;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Developer;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Scripting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Application;

public sealed record ScriptCompilationRequest(string SourcePath, IReadOnlyList<string> Arguments, TimeSpan Timeout);
public enum ScriptArtifactFormat
{
    ExternalJson,
    CanonicalBinary
}
public sealed record ScriptArtifactRequest(string Directory, ScriptArtifactFormat Format);
public sealed record ScriptPreparationRequest(string ResultsDirectory, string ManifestBase, int Jobs,
    IReadOnlyList<string> Only, HistoryPolicy? HistoryPolicy = null);
public sealed record ScriptPreparedWorkflow(PreparedWorkflow Prepared, WorkflowPreflightResult? Preflight);
public enum ScriptExecutionFormat
{
    CanonicalBinary,
    HistoricalCMakeJson
}
public sealed record ScriptExecutionRequest(string ClientRequestId, ScriptPreparationRequest Preparation,
    ScriptExecutionFormat Format = ScriptExecutionFormat.CanonicalBinary)
{
    /// <summary>Returns a durable caller identity. Persist it before attempting admission.</summary>
    public static string ResolveRequestId(string? requested = null)
    {
        string requestId = requested ?? Guid.NewGuid().ToString("N");
        return string.IsNullOrWhiteSpace(requestId) || requestId.Any(char.IsControl)
            ? throw new ArgumentException("Expected a nonempty request ID without control characters.")
            : requestId;
    }

    /// <summary>Produces the existing deterministic relative output location for a durable request ID.</summary>
    public static string DefaultResultsDirectory(string requestId)
    {
        ArgumentNullException.ThrowIfNull(requestId);
        string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ResolveRequestId(requestId))));
        return ".cmakeworkflow/script-results/" + digest;
    }
}

/// <summary>Exact staged admission data. Preparing this object does not dispatch a workflow.</summary>
public sealed class ScriptExecutionPlan
{
    internal ScriptExecutionPlan(ScriptPreparedWorkflow preparation, string clientRequestId, ExecutionStartOptions? nativeRequest, ExecutionStartOptions? processRequest = null)
    {
        Preparation = preparation;
        ClientRequestId = clientRequestId;
        NativeRequest = nativeRequest;
        ProcessRequest = processRequest;
        HistoricalRequest = preparation.Preflight is { Valid: true } preflight
            ? preflight.CreateStartOptions(clientRequestId) with
            {
                Only = preflight.Only is null ? null : Array.AsReadOnly(preflight.Only.ToArray())
            }
            : null;
    }

    public ScriptPreparedWorkflow Preparation { get; }
    public string ClientRequestId { get; }
    public bool CanStart => Preparation.Preflight?.Valid != false;
    internal ExecutionStartOptions? NativeRequest { get; }
    internal ExecutionStartOptions? ProcessRequest { get; }
    internal StartWorkflowOptions? HistoricalRequest { get; }
}

/// <summary>Trusted controller-side script composition and prepare-only workflow operations.</summary>
/// <remarks>Compilation runs explicitly trusted C# using the installed SDK. Diagnostic streams
/// are owned by the caller. Preparing a workflow is not approval to start an execution.</remarks>
public interface IWorkflowScriptService
{
    Task<WorkflowManifest> CompileAsync(ScriptCompilationRequest request, Stream standardOutput, Stream standardError,
        CancellationToken ct = default);
    Task<AuthoredWorkflowArtifact> ExportAsync(WorkflowManifest manifest, ScriptArtifactRequest request,
        CancellationToken ct = default);
    Task<ScriptPreparedWorkflow> PrepareAsync(WorkflowManifest manifest, WorkflowService workflows,
        ScriptPreparationRequest request, CancellationToken ct = default);
    Task<ScriptExecutionPlan> PrepareExecutionAsync(WorkflowManifest manifest, WorkflowService workflows,
        ScriptExecutionRequest request, CancellationToken ct = default);
    Task<WorkflowOperation> StartAsync(ScriptExecutionPlan plan, CMakeWorkflowClient client, CancellationToken ct = default);
    Task<WorkflowOperation> RecoverAsync(ScriptExecutionPlan plan, CMakeWorkflowClient reconnectedClient, CancellationToken ct = default);
    void InitializeLocalWorkspaceForExecution(WorkflowManifest manifest, string workspace, ScriptExecutionFormat format);
}

internal sealed class WorkflowScriptService : IWorkflowScriptService
{
    public Task<WorkflowManifest> CompileAsync(ScriptCompilationRequest request, Stream standardOutput, Stream standardError,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WorkflowScriptCompiler.ComposeAsync(request.SourcePath, request.Arguments,
            standardOutput, standardError, request.Timeout, ct);
    }

    public async Task<AuthoredWorkflowArtifact> ExportAsync(WorkflowManifest manifest, ScriptArtifactRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(request);
        string directory = Path.GetFullPath(request.Directory);
        if (request.Format == ScriptArtifactFormat.ExternalJson)
        {
            return new(await manifest.SaveAsync(directory, ct), manifest.Sha256);
        }

        if (request.Format != ScriptArtifactFormat.CanonicalBinary)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Unsupported script artifact format.");
        }

        string frame = Path.Combine(directory, "workflow.capnp");
        if (manifest.Domain != "process")
        {
            return await WorkflowArtifactWriter.PublishAsync(manifest.ToDefinition(), frame, ct);
        }

        byte[] bytes = NativeProcessInput.EncodeDockerSubmission(ProcessWorkflowDomain.ValidatePlan(
            ProcessWorkflowDomain.FromDockerDefinition(manifest.ToDockerDefinition()), null));
        return new(frame, await WorkflowArtifactWriter.PublishFrameAsync(bytes, frame, ct));
    }

    public async Task<ScriptPreparedWorkflow> PrepareAsync(WorkflowManifest manifest, WorkflowService workflows,
        ScriptPreparationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(workflows);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Only);
        if (manifest.Domain == "process" && request.Only.Count != 0)
        {
            throw new ArgumentException("Choose the roots in the typed process workflow composition before staging.");
        }

        PreparedWorkflow prepared = await manifest.PrepareAsync(workflows, request.ResultsDirectory, request.ManifestBase, ct);
        if (manifest.Domain == "process")
        {
            return new(prepared, null);
        }

        WorkflowPreflightResult preflight = await workflows.PreflightAsync(new WorkflowPreflightOptions(
            prepared.Manifest, prepared.ManifestSha256, request.Jobs, prepared.ResultsDirectory)
        {
            Only = request.Only,
            HistoryPolicy = request.HistoryPolicy
        }, ct);
        return new(prepared, preflight);
    }

    public async Task<ScriptExecutionPlan> PrepareExecutionAsync(WorkflowManifest manifest, WorkflowService workflows,
        ScriptExecutionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(workflows);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Preparation);
        ArgumentNullException.ThrowIfNull(request.Preparation.Only);
        ArgumentNullException.ThrowIfNull(request.ClientRequestId);
        _ = ScriptExecutionRequest.ResolveRequestId(request.ClientRequestId);

        if (request.Format is not (ScriptExecutionFormat.CanonicalBinary or ScriptExecutionFormat.HistoricalCMakeJson))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Unsupported script execution format.");
        }

        ScriptPreparationRequest options = request.Preparation;
        if (manifest.Domain == "process" || request.Format == ScriptExecutionFormat.HistoricalCMakeJson)
        {
            ScriptPreparedWorkflow plan = await PrepareAsync(manifest, workflows, options, ct);
            ExecutionStartOptions? process = manifest.Domain == "process"
                ? new("process", request.ClientRequestId, plan.Prepared.Manifest, plan.Prepared.ManifestSha256,
                    options.Jobs, plan.Prepared.ResultsDirectory)
                {
                    HistoryPolicy = options.HistoryPolicy
                }
                : null;
            return new(plan, request.ClientRequestId, null, process);
        }

        byte[] frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(manifest.ToDefinition())));
        PreparedWorkflow prepared = await workflows.PrepareBinaryManifestAsync(frame, options.ResultsDirectory, options.ManifestBase, ct);
        ExecutionStartOptions native = new("cmake-capnp-v1", request.ClientRequestId, prepared.Manifest,
            prepared.ManifestSha256, options.Jobs, prepared.ResultsDirectory)
        {
            Only = options.Only.Count == 0 ? null : Array.AsReadOnly(options.Only.ToArray()),
            HistoryPolicy = options.HistoryPolicy
        };
        return new(new(prepared, null), request.ClientRequestId, native);
    }

    public Task<WorkflowOperation> StartAsync(ScriptExecutionPlan plan, CMakeWorkflowClient client, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(client);
        return (plan.CanStart, plan.NativeRequest, plan.HistoricalRequest, plan.ProcessRequest) switch
        {
            (false, _, _, _) => throw new InvalidOperationException("The workflow preflight was not valid."),
            (_, ExecutionStartOptions native, _, _) => client.Executions.StartAsync(native, ct),
            (_, _, StartWorkflowOptions historical, _) => client.Workflows.StartAsync(historical, ct),
            (_, _, _, ExecutionStartOptions process) => client.Executions.StartAsync(process, ct),
            _ => throw new InvalidOperationException("Expected process admission options.")
        };
    }

    public async Task<WorkflowOperation> RecoverAsync(ScriptExecutionPlan plan, CMakeWorkflowClient reconnectedClient, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(reconnectedClient);
        if (!plan.CanStart)
        {
            throw new InvalidOperationException("The workflow preflight was not valid.");
        }

        if (plan.NativeRequest is not null)
        {
            return await reconnectedClient.Executions.StartAsync(plan.NativeRequest, ct);
        }

        OperationSnapshot found = await reconnectedClient.Operations.FindAsync(plan.ClientRequestId, ct);
        return found.ManifestSha256.Equals(plan.Preparation.Prepared.ManifestSha256, StringComparison.OrdinalIgnoreCase)
            ? reconnectedClient.Operations.GetHandle(found.OperationId)
            : throw new InvalidDataException("The recovered operation has a different manifest digest.");
    }

    public void InitializeLocalWorkspaceForExecution(WorkflowManifest manifest, string workspace, ScriptExecutionFormat format)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Domain == "process" && format == ScriptExecutionFormat.CanonicalBinary)
        {
            BinaryWorkflowAdmission.InitializeWorkspace(workspace);
        }
    }
}

/// <summary>Registers trusted script composition over the existing Developer and Scripting SDKs.</summary>
public sealed class WorkflowScriptModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("cmwf.application.scripting", new Version(1, 0), new Version(1, 0), []);

    public void Configure(IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.Services.AddScoped<IWorkflowScriptService, WorkflowScriptService>();
    }
}
