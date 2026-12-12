using System.Text.Json;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Contracts.DotNet;

namespace CMakeWorkflow.Client.Workflows;

// One SDK entry for domain-qualified operations; existing Workflows stays intact.
/// <summary>Domain-qualified execution facade borrowing the client connection.</summary>
public sealed class ExecutionService(CMakeWorkflowClient client)
{
    /// <summary>Inspects packages and resolves requirements on the connected Host without running project code.</summary>
    public Task<NodeProjectInspection> InspectNodeProjectsAsync(NodeProjectQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        client.RequireCapability("node/inspect");
        return client.Proxy.InspectNodeProjectsAsync(query, cancellationToken);
    }

    /// <summary>Discovers .NET projects and reports whether authorized MSBuild evaluation evidence is available.</summary>
    public Task<DotNetProjectInspection> InspectDotNetProjectsAsync(DotNetProjectQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        client.RequireCapability("dotnet/inspect");
        return client.Proxy.InspectDotNetProjectsAsync(query, cancellationToken);
    }

    /// <summary>Returns a verified terminal process-domain report.</summary>
    /// <remarks>
    /// Unavailable until durable finalization. Canceling this read does not affect execution.
    /// </remarks>
    public Task<System.Text.Json.JsonElement> GetReportAsync(string operationId,
        CancellationToken cancellationToken = default)
    {
        client.RequireCapability("execution/report");
        return client.Proxy.ExecutionReportAsync(new(operationId), cancellationToken);
    }

    /// <summary>Reads typed outcome fields from verified process-domain evidence.</summary>
    public async Task<NodeWorkflowOutcome> GetNodeReportAsync(string operationId,
        CancellationToken cancellationToken = default)
    {
        JsonElement verified = await GetReportAsync(operationId, cancellationToken);
        return verified.Deserialize(NodeWorkflowJson.Default.NodeWorkflowOutcome)
            ?? throw new InvalidDataException("The Host did not return a process outcome.");
    }

    /// <summary>Submits a prepared typed Node.js workflow into the durable process domain.</summary>
    public Task<WorkflowOperation> StartNodeAsync(PreparedWorkflow workflow, string clientRequestId, int jobs = 1,
        HistoryPolicy? historyPolicy = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return StartAsync(new("process", clientRequestId, workflow.Manifest, workflow.ManifestSha256, jobs,
            workflow.ResultsDirectory)
        {
            HistoryPolicy = historyPolicy
        }, cancellationToken);
    }

    /// <summary>Submits immutable input to a Host-supported durable execution domain.</summary>
    /// <remarks>
    /// Save ClientRequestId before calling. Identical admission identities reuse acceptance; conflicting reuse is rejected.
    /// Cancellation or transport failure can occur after acceptance; find the ID in the same workspace before retrying.
    /// No automatic retry/reconnect occurs. Request operation cancellation explicitly on the returned handle.
    /// </remarks>
    /// <param name="options">Domain and Host-side admission parameters.</param>
    /// <param name="cancellationToken">Cancels the RPC, not accepted execution.</param>
    /// <returns>A handle bound to this client; acceptance is not completion.</returns>
    public async Task<WorkflowOperation> StartAsync(ExecutionStartOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        client.RequireCapability("execution/start");
        if (options.Domain == "cmake-capnp-v1")
        {
            client.RequireCapability("execution/cmake-capnp-v1");
        }

        if (string.IsNullOrWhiteSpace(options.ClientRequestId))
        {
            throw new ArgumentException("A durable ClientRequestId is required.");
        }

        OperationSnapshot accepted = await client.Proxy.ExecutionStartAsync(options, cancellationToken);
        return new WorkflowOperation(client, accepted.OperationId);
    }
}
