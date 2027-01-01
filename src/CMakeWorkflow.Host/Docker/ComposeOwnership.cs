using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Execution;

internal static class ComposeOwnership
{
    internal static string Project(DockerIntent item) => Guid.TryParseExact(item.Token, "N", out _)
        ? "cmwf-" + item.Token
        : throw new InvalidDataException("Invalid Compose ownership token.");

    internal static async Task<string> BindAsync(ProcessWorkflowNode node, ProcessWorkflowManifest manifest,
        WorkspaceReadPaths paths, string operation, string target, CancellationToken cancellationToken)
    {
        DockerExecutionSpec spec = node.Docker!;
        using EngineHttp engine = new(spec.Endpoint!);
        _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
        if (spec.Kind is VolumeCreate or VolumeInspect or VolumeRemove)
        {
            string volume = DockerProcessAdapter.Identity(operation);
            if (spec.Kind is VolumeInspect or VolumeRemove)
            {
                await engine.VerifyVolumeAsync(target, volume, cancellationToken);
            }

            return volume;
        }

        if (spec.Kind is ComposeBuild or ComposePull)
        {
            return DockerProcessAdapter.Identity(operation);
        }

        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory);
        if (spec.Kind is ComposeUp or ComposeJob)
        {
            return Project(store.ArmDockerCleanup(operation, node.Id));
        }

        string producer = DockerProcessContract.RequireProducer(
            manifest.Nodes.ToDictionary(item => item.Id, StringComparer.Ordinal), node, ComposeUp);
        DockerIntent intent = store.DockerIntents(operation, true).Single(item => item.Node == producer);
        string project = Project(intent);
        if (intent.State != "running" || intent.Resource != project)
        {
            throw new InvalidOperationException("The managed Compose project is no longer active.");
        }

        if (spec.Kind == ComposeDown)
        {
            foreach (bool network in new[] { false, true })
            {
                foreach (string id in await engine.ProjectIdsAsync(project, network, cancellationToken))
                {
                    EngineObject? member = await engine.InspectAsync(network, id, cancellationToken);
                    if (member is null || !Matches(member, id, project, network))
                    {
                        throw new InvalidDataException("Unverified Compose member prevents down.");
                    }
                }
            }
        }

        return project;
    }

    // A CLI failure alone cannot distinguish a failed job from a failed launch.
    internal static async Task<bool> ConfirmJobAsync(ProcessRunPersistence persistence, string node,
        DockerExecutionSpec spec, int exitCode, CancellationToken cancellationToken)
    {
        DockerIntent item = persistence.Store.DockerIntents(persistence.OperationId, true).Single(i => i.Node == node);
        string project = Project(item);
        using EngineHttp engine = new(spec.Endpoint!);
        _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
        bool confirmed = false;
        foreach (string id in await engine.ProjectIdsAsync(project, false, cancellationToken))
        {
            EngineObject? member = await engine.InspectAsync(false, id, cancellationToken);
            if (member is null || !Matches(member, id, project, false))
            {
                return false;
            }

            if (member.Component == spec.Service)
            {
                if (confirmed || member.State != "exited" || member.ExitCode != exitCode)
                {
                    return false;
                }

                confirmed = true;
            }
        }

        return confirmed;
    }

    internal static void Acknowledge(ProcessRunPersistence persistence, string node)
    {
        DockerIntent item = persistence.Store.DockerIntents(persistence.OperationId, true).Single(i => i.Node == node);
        persistence.Store.RecordDockerState(item, "running", Project(item));
    }

    internal static bool Matches(EngineObject resource, string id, string project, bool network)
    {
        bool named = network
            ? resource.Name == project + "_" + resource.Component
            : resource.Replica is { Length: > 0 } replica && replica.All(char.IsAsciiDigit) &&
              resource.Name == project + "-" + resource.Component + "-" + replica &&
              resource.ConfigHash is { Length: 64 } hash && hash.All(char.IsAsciiHexDigitLower);
        return named && resource.Id == id && resource.Project == project &&
               !string.IsNullOrEmpty(resource.Component) && !string.IsNullOrEmpty(resource.ComposeVersion);
    }

    // Never rerun up/down or interpret changed project files. External resources and volumes are retained.
    internal static async Task CleanupAsync(EngineHttp engine, DurableAcceptanceStore store, DockerIntent item,
        DockerExecutionSpec spec, CancellationToken cancellationToken)
    {
        string project = Project(item);
        bool unresolved = false;
        foreach (bool network in new[] { false, true })
        {
            _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
            string[] ids = await engine.ProjectIdsAsync(project, network, cancellationToken);
            foreach (string id in ids)
            {
                EngineObject? resource = await engine.InspectAsync(network, id, cancellationToken);
                if (resource is null)
                {
                    continue;
                }

                if (!Matches(resource, id, project, network))
                {
                    unresolved = true;
                    continue;
                }

                store.RecordDockerState(item, "orphaned", null, resource.State);
                _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
                await engine.RemoveAsync(network, id, cancellationToken);
            }

            _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
            unresolved |= (await engine.ProjectIdsAsync(project, network, cancellationToken)).Length != 0;
        }

        if (unresolved)
        {
            store.RecordDockerState(item, "orphaned", null, "project_members_remain");
        }
        else if (item.Resource == project)
        {
            store.RecordDockerState(item, "completed", null);
        }
        else
        {
            store.RecordDockerState(item, "interrupted", null, "compose_up_unconfirmed");
        }
    }
}
