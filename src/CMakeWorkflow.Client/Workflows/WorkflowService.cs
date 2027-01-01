using System.Text.Json;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Client.Protocol;
using CMakeWorkflow.Client.Recipes;

namespace CMakeWorkflow.Client.Workflows;

/// <summary>Workflow planning and admission facade borrowing the client connection.</summary>
/// <remarks>
/// Paths are Host filesystem paths and are sent unchanged, including over SSH.
/// Calls do not automatically reconnect or retry. Preflight is advisory; start rechecks admission requirements.
/// </remarks>
public sealed class WorkflowService(CMakeWorkflowClient client)
{
    /// <summary>Publishes and verifies an experiment bundle in the initialized Linux workspace.</summary>
    /// <remarks>An identical request may be retried. Staging does not start a workflow.</remarks>
    public Task<ExperimentStageReceipt> StageExperimentAsync(ExperimentStageRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        client.RequireCapability("experiment/stage");
        if (request.BinaryManifest.HasValue)
        {
            client.RequireCapability("experiment/binary-v1");
        }

        return RpcRefusals.TranslateAsync(() => client.Proxy.StageExperimentAsync(request, ct));
    }

    /// <summary>Stages a typed Docker graph as the Host's canonical binary process input.</summary>
    public async Task<PreparedWorkflow> PrepareDockerAsync(DockerWorkflowDefinition workflow,
        string hostResultsDirectory, string manifestBase = ".", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostResultsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestBase);
        client.RequireCapability("workflow/prepareDocker");
        WorkflowManifestPreparationReceipt receipt = await RpcRefusals.TranslateAsync(() =>
            client.Proxy.PrepareDockerAsync(new(manifestBase, hostResultsDirectory, workflow), ct));
        return receipt is { SchemaVersion: 1, ManifestSha256.Length: 64 } &&
               receipt.ManifestSha256.All(Uri.IsHexDigit) && !string.IsNullOrWhiteSpace(receipt.Manifest) &&
               !string.IsNullOrWhiteSpace(receipt.ResultsDirectory)
            ? new(receipt.SchemaVersion, receipt.Manifest, receipt.ManifestSha256, receipt.ResultsDirectory)
            : throw new InvalidDataException("Invalid Host Docker preparation receipt.");
    }

    /// <summary>Delivers a bounded immutable manifest through the connected Host transport.</summary>
    /// <remarks>Use an existing workspace-relative base. Identical preparations reuse the same content-addressed path.
    /// The receipt is suitable for preflight. It does not admit execution or reserve a results directory.</remarks>
    public async Task<PreparedWorkflow> PrepareManifestAsync(ReadOnlyMemory<byte> manifest, string sha256,
        string hostResultsDirectory, string manifestBase = ".", CancellationToken ct = default)
    {
        client.RequireCapability("workflow/prepareManifest");
        ArgumentException.ThrowIfNullOrWhiteSpace(hostResultsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestBase);
        if (manifest.Length is <= 0 or > WorkflowManifestPreparation.MaximumBytes ||
            sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("Expected up to 1 MiB of manifest bytes and their SHA-256 digest.");
        }

        byte[] bytes = manifest.ToArray();
        string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        if (!digest.Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Manifest SHA-256 differs from its declared digest.");
        }

        WorkflowManifestPreparationReceipt receipt = await RpcRefusals.TranslateAsync(() =>
            client.Proxy.PrepareManifestAsync(new(manifestBase, hostResultsDirectory, digest, bytes), ct));
        return receipt.SchemaVersion == 1 && receipt.ManifestSha256 == digest &&
               !string.IsNullOrWhiteSpace(receipt.Manifest) && !string.IsNullOrWhiteSpace(receipt.ResultsDirectory)
            ? new(receipt.SchemaVersion, receipt.Manifest, receipt.ManifestSha256, receipt.ResultsDirectory)
            : throw new InvalidDataException("Invalid Host manifest preparation receipt.");
    }

    /// <summary>Stages a canonical binary workflow over the connected local or SSH transport.</summary>
    /// <remarks>Frames up to 1 MiB reuse the existing bounded RPC transfer envelope. The Host probes by digest before uploading.</remarks>
    public async Task<PreparedWorkflow> PrepareBinaryManifestAsync(ReadOnlyMemory<byte> frame,
        string hostResultsDirectory, string manifestBase = ".", CancellationToken ct = default)
    {
        client.RequireCapability("workflow/prepareBinaryManifest");
        ArgumentException.ThrowIfNullOrWhiteSpace(hostResultsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestBase);
        if (frame.Length is < 16 or > WorkflowManifestPreparation.MaximumBytes)
        {
            throw new ArgumentException("Expected a binary workflow frame of at most 1 MiB.", nameof(frame));
        }

        byte[] bytes = frame.ToArray();
        string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        WorkflowManifestPreparation request = new(manifestBase, hostResultsDirectory, digest,
            ReadOnlyMemory<byte>.Empty);
        WorkflowManifestPreparationReceipt? receipt =
            await RpcRefusals.TranslateAsync(() => client.Proxy.PrepareBinaryManifestAsync(request, ct));
        receipt ??= await RpcRefusals.TranslateAsync(() => client.Proxy.PrepareBinaryManifestAsync(
            request with { ManifestBytes = bytes }, ct));
        return receipt is { SchemaVersion: 1 } && receipt.ManifestSha256 == digest &&
               !string.IsNullOrWhiteSpace(receipt.Manifest) && !string.IsNullOrWhiteSpace(receipt.ResultsDirectory)
            ? new(receipt.SchemaVersion, receipt.Manifest, receipt.ManifestSha256, receipt.ResultsDirectory)
            : throw new InvalidDataException("Invalid Host binary preparation receipt.");
    }

    /// <summary>Submits a workflow through durable Host admission.</summary>
    /// <remarks>
    /// Save ClientRequestId before calling. Identical request identities reuse acceptance; changed parameters under the same ID conflict.
    /// An RPC cancellation or lost reply can race with durable acceptance and dispatch: neither proves rejection or stops accepted work.
    /// Find by the saved ID in the same workspace after reconnecting; never generate a new ID to retry an uncertain start.
    /// Use WorkflowOperation.RequestCancellationAsync to request stopping the operation.
    /// Acceptance does not guarantee successful planning, dispatch or completion.
    /// </remarks>
    /// <param name="options">Immutable admission identity, expected manifest hash, parallelism and results path.</param>
    /// <param name="ct">Cancels this RPC; independent of the accepted operation lifetime.</param>
    /// <returns>A non-owning handle to the accepted operation, bound to this client.</returns>
    public async Task<WorkflowOperation> StartAsync(StartWorkflowOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        client.RequireCapability("workflow/start");
        if (options.HistoryPolicy is not null)
        {
            client.RequireCapability("workflow/historyPolicy");
        }

        if (options.Only is { Count: > 0 })
        {
            client.RequireCapability("workflow/nodeSelection");
        }

        if (string.IsNullOrWhiteSpace(options.ClientRequestId))
        {
            throw new ArgumentException("ClientRequestId is required.");
        }

        OperationSnapshot result = await RpcRefusals.TranslateAsync(() => client.Proxy.StartAsync(options, ct));
        return new WorkflowOperation(client, result.OperationId);
    }

    /// <summary>Validates exact Host manifest bytes and the prospective DAG without dispatch.</summary>
    /// <remarks>
    /// The result describes current Host observations; it reserves no build trees or future execution capacity.
    /// Cancellation stops the request, with no durable operation cancellation. RPC failures propagate without automatic retry.
    /// </remarks>
    public Task<WorkflowPreflightResult> PreflightAsync(WorkflowPreflightOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        client.RequireCapability("workflow/preflight");
        if (options.HistoryPolicy is not null)
        {
            client.RequireCapability("workflow/historyPolicy");
        }

        if (options.Only is { Count: > 0 })
        {
            client.RequireCapability("workflow/nodeSelection");
        }

        return RpcRefusals.TranslateAsync(() => client.Proxy.PreflightAsync(options, ct));
    }

    /// <summary>Preflights a prepared typed recipe without dispatch.</summary>
    /// <remarks>
    /// The result describes current Host observations; it reserves no build trees or future execution capacity.
    /// Cancellation stops the request, with no durable operation cancellation. RPC failures propagate without automatic retry.
    /// </remarks>
    public Task<WorkflowPreflightResult> PreflightAsync(PreparedRecipe prepared, int jobs,
        string resultsDirectory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        return PreflightAsync(new(prepared.Manifest, prepared.ManifestSha256, jobs, resultsDirectory), ct);
    }

    /// <summary>Preflights a prepared benchmark without dispatch.</summary>
    /// <remarks>
    /// The result describes current Host observations; it reserves no build trees or future execution capacity.
    /// Cancellation stops the request, with no durable operation cancellation. RPC failures propagate without automatic retry.
    /// </remarks>
    public Task<WorkflowPreflightResult> PreflightAsync(PreparedBenchmark prepared, int jobs,
        string resultsDirectory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        return PreflightAsync(new(prepared.Manifest, prepared.ManifestSha256, jobs, resultsDirectory), ct);
    }

    /// <summary>Preflights a prepared workflow without dispatch.</summary>
    /// <remarks>
    /// The result describes current Host observations; it reserves no build trees or future execution capacity.
    /// Cancellation stops the request, with no durable operation cancellation. RPC failures propagate without automatic retry.
    /// </remarks>
    public Task<WorkflowPreflightResult> PreflightAsync(PreparedWorkflow prepared, int jobs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        return PreflightAsync(new(prepared.Manifest, prepared.ManifestSha256, jobs,
            prepared.ResultsDirectory), ct);
    }

    /// <summary>Reads the Host manifest and returns its plan without starting workflow nodes.</summary>
    /// <remarks>
    /// The result describes current Host observations; it reserves no build trees or future execution capacity.
    /// Cancellation stops the request, with no durable operation cancellation. RPC failures propagate without automatic retry.
    /// </remarks>
    public Task<JsonElement> PlanAsync(string manifest, CancellationToken ct = default)
    {
        client.RequireCapability("workflow/plan");
        // InvokeWithCancellationAsync explicitly binds ct as the RPC invocation
        // cancellation token, never as a serialized member of the params array.
        return client.InvokePlanAsync(new PlanRequest(manifest), ct);
    }
}