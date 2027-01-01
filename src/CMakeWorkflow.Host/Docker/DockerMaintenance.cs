using System.Text.Json;
using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Execution;

internal static class DockerMaintenance
{
    // One workspace sweep on initialization or retry. The ordinary operation lease excludes live and resumed runs.
    internal static async Task<bool> RecoverAsync(WorkspaceReadPaths paths, CancellationToken cancellationToken)
    {
        if (!File.Exists(WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory)))
        {
            return false;
        }

        using FileStream deployment = WorkspaceDeploymentLease.Open(paths.WorkspaceDirectory, exclusive: false);
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory);
        foreach (string operation in store.DockerIntents(null, true).Select(item => item.Operation)
                     .Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(operation, "N", out _))
            {
                continue;
            }

            try
            {
                string file = paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow",
                    "execution-locks", operation + ".lock"));
                await RecoverOperationAsync(file, store, operation, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
            {
                // A contended or unavailable lease cannot authorize any cleanup.
            }
        }

        return store.DockerIntents(null, true).Count != 0;
    }

    private static async Task RecoverOperationAsync(string file, DurableAcceptanceStore store, string operation,
        CancellationToken cancellationToken)
    {
        await using FileStream lease = new(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await ReconcileAsync(store, operation, cancellationToken);
    }

    internal static async Task ReconcileAsync(DurableAcceptanceStore store, string operation,
        CancellationToken cancellationToken)
    {
        foreach (DockerIntent item in store.DockerIntents(operation, true))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                DockerExecutionSpec? spec = store.ReadProcessPlan(operation).Nodes.Single(node => node.Id == item.Node).Docker;
                if (spec is not { CleanupOnExit: true, DaemonId: not null } ||
                    spec.Kind is not (DockerOperationKind.ContainerCreate or DockerOperationKind.NetworkCreate
                        or DockerOperationKind.ComposeUp or DockerOperationKind.ComposeJob) ||
                    store.GetDispatchCheckpoint(operation) is null)
                {
                    throw new InvalidDataException("No matching cleanup authority.");
                }

                await AttemptAsync(store, item, spec, cancellationToken);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                or OperationCanceledException or InvalidDataException or JsonException or KeyNotFoundException
                or ArgumentException or NotSupportedException or System.Security.Cryptography.CryptographicException
                or UnauthorizedAccessException)
            {
                store.RecordDockerState(item, "unknown", null, error.GetType().Name);
            }
        }
    }

    private static async Task AttemptAsync(DurableAcceptanceStore store, DockerIntent item, DockerExecutionSpec spec,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using EngineHttp engine = new(spec.Endpoint!);
        if (spec.Kind is DockerOperationKind.ComposeUp or DockerOperationKind.ComposeJob)
        {
            await ComposeOwnership.CleanupAsync(engine, store, item, spec, deadline.Token);
            return;
        }

        await ApplyAsync(engine, item, spec, (state, id, reason) =>
            store.RecordDockerState(item, state, id, reason), deadline.Token);
    }

    internal static async Task ApplyAsync(IDockerEngineBackend engine, DockerIntent item, DockerExecutionSpec spec,
        Action<string, string?, string?> record, CancellationToken cancellationToken)
    {
        bool network = spec.Kind == DockerOperationKind.NetworkCreate;
        string name = DockerProcessAdapter.Identity(item.Operation);
        _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
        EngineObject? current = await engine.InspectAsync(network, item.Resource ?? name, cancellationToken);
        if (current is null)
        {
            // With no creation acknowledgement the original request may still be in flight.
            if (item.Resource is null)
            {
                record("interrupted", null, "creation_unconfirmed");
            }
            else
            {
                record("completed", item.Resource, null);
            }

            return;
        }

        if (current.Owner != name || current.Name != name || current.Token != item.Token ||
            (item.Resource is not null && item.Resource != current.Id))
        {
            record("orphaned", null, "ownership_mismatch");
            return;
        }

        record("orphaned", current.Id, current.State);
        _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
        await engine.RemoveAsync(network, current.Id, cancellationToken);
        _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
        if (await engine.InspectAsync(network, current.Id, cancellationToken) is null)
        {
            record("completed", current.Id, null);
        }
        else
        {
            record("orphaned", current.Id, "removal_unconfirmed");
        }
    }
}
