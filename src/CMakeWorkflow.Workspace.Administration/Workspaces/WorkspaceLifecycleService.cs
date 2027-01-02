using System.Collections.Immutable;
using System.Globalization;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Developer.Workspaces;

/// <summary>Explicit offline workspace archive, restore and retirement administration.</summary>
/// <remarks>The supplied catalog is the existing workspace authority. The service uses existing lifecycle,
/// storage ownership and quiescence boundaries; plans never authorize the later apply. Only exact approved
/// file plans or an already admitted restore can mutate lifecycle state.</remarks>
internal static class WorkspaceLifecycleService
{
    public static LifecycleCapabilities Capabilities(WorkspaceCatalog catalog, WorkspaceId id)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        WorkspaceGraphScope scope = catalog.ReadGraphScope(id);
        ImmutableArray<LifecycleDomainCapability> domains =
        [
            .. scope.Bindings.Select(binding => new LifecycleDomainCapability(binding.Domain,
                binding.Domain.Mode == WorkspaceStorageMode.Shared
                    ? "SharedDependency"
                    :
                    scope.Deployment is { } path && WorkspaceStorageProbe.Contains(path, binding.Domain.Location)
                        ?
                        "ThroughDeployment"
                        :
                        CollectionPlanner.Supports(binding.Domain)
                            ? "StandaloneDocumentStore"
                            : "RequiresVerifiedDeploymentCompanion"))
        ];
        return new(scope.Workspace, scope.Deployment, domains);
    }

    public static async Task<LifecyclePlanProjection> PlanArchiveAsync(WorkspaceCatalog catalog, WorkspaceId id,
        string archivePath, string path, Guid operation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        string archive = WorkspaceStorageProbe.Canonical(archivePath);
        return await WorkspaceGraphInspection.WithLifecycleBoundaryAsync(catalog, id, restoring: false, inventory: true,
            async (scope, graph) =>
            {
                RequireOutput(catalog, archive);
                WorkspaceLifecycleStatus status = catalog.InspectLifecycle(id);
                RequireActive(status);
                WorkspaceLifecyclePlan plan =
                    await CaptureAsync(catalog, scope, graph!, status, archive, operation, ct);
                return await WritePlanAsync(catalog, path, plan, ct);
            }, ct);
    }

    public static async Task<LifecyclePlanProjection> PlanTransitionAsync(WorkspaceCatalog catalog,
        WorkspaceLifecycleKind kind, string archivePath, string sha,
        string path, Guid operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (kind is not (WorkspaceLifecycleKind.Restore or WorkspaceLifecycleKind.Retirement))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "Only restore or retirement is a transition plan.");
        }

        string archive = WorkspaceStorageProbe.Canonical(archivePath);
        WorkspaceLifecyclePlan source = await VerifyArchiveAsync(archive, sha, ct);
        return await WorkspaceGraphInspection.WithLifecycleBoundaryAsync(catalog, source.Workspace,
            restoring: kind == WorkspaceLifecycleKind.Restore,
            inventory: kind == WorkspaceLifecycleKind.Retirement, async (scope, graph) =>
            {
                WorkspaceLifecycleStatus status = catalog.InspectLifecycle(source.Workspace);
                if (status.PendingOperation is not null)
                {
                    throw new InvalidOperationException("Workspace has a pending lifecycle intent.");
                }

                RequireSourceAuthority(catalog, scope, status, source, sha, ct);
                ImmutableArray<string> vacant = [];
                if (kind == WorkspaceLifecycleKind.Retirement)
                {
                    RequireActive(status);
                    RequireStopped(graph!, retirement: true);
                    _ = await VerifyDestinationsAsync(source, allowMissing: false, ct);
                }
                else
                {
                    RequireCheckpoints(source,
                        status.State == WorkspaceLifecycleState.Retired ? RetirementMarker(source, sha) : null, null);
                    vacant = await VerifyDestinationsAsync(source, allowMissing: true, ct);
                }

                WorkspaceLifecyclePlan plan = new(kind, scope.Catalog, source.Workspace, scope.Workspace.Revision,
                    status.State, operation,
                    archive, sha, source.Runtime, source.Retention, source.History, scope.Workspace,
                    OrderedBindings(scope), [], null, vacant, source.Destinations, []);
                return await WritePlanAsync(catalog, path, plan, ct);
            }, ct);
    }

    public static async Task<WorkspaceLifecycleReceipt> ApplyFileAsync(WorkspaceCatalog catalog,
        WorkspaceLifecycleKind kind, string file, string sha, Guid operation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        byte[] frame = await ReadFrameAsync(file, sha, ct);
        return await ApplyAsync(catalog, kind, frame, operation, ct);
    }

    public static async Task<WorkspaceLifecycleReceipt> ResumeAsync(WorkspaceCatalog catalog, Guid operation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        WorkspaceLifecycleRecord record = catalog.ReadLifecycleOperation(operation, recover: true) ??
                                          throw new KeyNotFoundException("Workspace restore is not admitted.");
        return await ApplyAsync(catalog, WorkspaceLifecycleKind.Restore, record.Frame, operation, ct);
    }

    internal static async Task<WorkspaceLifecycleReceipt> ApplyAsync(WorkspaceCatalog catalog,
        WorkspaceLifecycleKind kind, byte[] frame, Guid operation, CancellationToken ct)
    {
        WorkspaceLifecyclePlan plan = WorkspaceLifecyclePlan.Decode(frame);
        string sha = WorkspaceIdentity.Digest(frame);
        WorkspaceLifecycleRecord? prior = catalog.ReadLifecycleOperation(operation, recover: true);
        if (plan.Operation != operation || plan.Kind != kind || plan.Catalog != catalog.CatalogIdentity())
        {
            throw new InvalidDataException("Plan does not match the reviewed Workspace lifecycle operation.");
        }

        CheckReplay(prior, sha);
        if (prior?.Receipt is { } replay && (kind != WorkspaceLifecycleKind.Restore ||
                                             !plan.Destinations.Any(path =>
                                                 Matches(DeploymentStorageLease.Checkpoint(path), RestoreMarker(sha)))))
        {
            return replay;
        }

        bool restoring = kind != WorkspaceLifecycleKind.Archive;
        return await WorkspaceGraphInspection.WithLifecycleBoundaryAsync(catalog, plan.Workspace, restoring,
            inventory: kind == WorkspaceLifecycleKind.Archive, async (scope, graph) =>
            {
                WorkspaceLifecycleRecord? current = catalog.ReadLifecycleOperation(operation);
                CheckReplay(current, sha);
                if (current?.Receipt is { } completed)
                {
                    if (kind == WorkspaceLifecycleKind.Restore)
                    {
                        if (plan.Destinations.All(path => path == scope.Deployment ||
                                                          scope.Bindings.Any(binding =>
                                                              binding.Domain.Location == path)))
                        {
                            ClearOwnedCheckpoints(plan.Destinations, RestoreMarker(sha), scope.Deployment);
                        }
                    }

                    return completed;
                }

                WorkspaceLifecycleStatus status = catalog.InspectLifecycle(plan.Workspace);
                if (status.Workspace != plan.Descriptor || status.State != plan.State ||
                    !OrderedBindings(scope).SequenceEqual(plan.Bindings) ||
                    (status.PendingOperation is { } pending && pending != operation))
                {
                    throw new InvalidOperationException("Workspace identity, revision, or storage bindings changed.");
                }

                catalog.RequireLifecycleExternalPath(plan.Archive);
                catalog.RequireNoPendingCollection(plan.Workspace);
                if (kind == WorkspaceLifecycleKind.Archive)
                {
                    if (current is null || !Directory.Exists(plan.Archive))
                    {
                        WorkspaceLifecyclePlan fresh = await CaptureAsync(catalog, scope, graph!, status, plan.Archive,
                            operation, ct);
                        if (!frame.AsSpan().SequenceEqual(fresh.Encode()))
                        {
                            throw new InvalidOperationException("Reviewed Workspace archive plan is stale.");
                        }
                    }

                    if (current is null && Path.Exists(plan.Archive))
                    {
                        throw new IOException("An archive destination already exists.");
                    }
                }

                WorkspaceLifecyclePlan source = kind == WorkspaceLifecycleKind.Archive
                    ? plan
                    : await VerifyArchiveAsync(plan.Archive, plan.ArchiveSha!, ct);
                byte[]? retirement =
                    source.Deployment is null ? null : RetirementMarker(source, plan.ArchiveSha ?? sha);
                byte[] restore = RestoreMarker(sha);
                if (kind != WorkspaceLifecycleKind.Archive)
                {
                    if (!plan.Destinations.SequenceEqual(source.Destinations))
                    {
                        throw new InvalidDataException("The reviewed archive destination vector changed.");
                    }

                    RequireSourceAuthority(catalog, scope, status, source, plan.ArchiveSha!, ct);
                    RequireCheckpoints(source,
                        current is not null || status.State == WorkspaceLifecycleState.Retired ? retirement : null,
                        current is not null && kind == WorkspaceLifecycleKind.Restore ? restore : null);
                    ImmutableArray<string> absent =
                        await VerifyDestinationsAsync(source, kind == WorkspaceLifecycleKind.Restore, ct);
                    if (kind == WorkspaceLifecycleKind.Restore && (absent.Any(path => !plan.Vacant.Contains(path)) ||
                                                                   (current is null &&
                                                                    !absent.SequenceEqual(plan.Vacant)) ||
                                                                   (current is not null && plan.Vacant.Except(absent)
                                                                       .Any(path =>
                                                                           !Matches(
                                                                               DeploymentStorageLease.Checkpoint(path),
                                                                               restore)))))
                    {
                        throw new InvalidOperationException("A restore destination changed after review.");
                    }

                    if (kind == WorkspaceLifecycleKind.Retirement)
                    {
                        RequireRetirable(catalog.InspectRetention(plan.Workspace, ct));
                    }
                }

                current ??= await catalog.AdmitLifecycleAsync(new(operation, plan.Catalog, plan.Workspace,
                    plan.Revision, plan.State, kind,
                    plan.ArchiveSha ?? sha, sha), frame, ct);
                switch (kind)
                {
                    case WorkspaceLifecycleKind.Archive:
                        await PublishArchiveAsync(catalog, scope.EvidencePath, plan, frame, sha, ct);
                        break;
                    case WorkspaceLifecycleKind.Retirement:
                        if (retirement is not null)
                        {
                            await InstallCheckpointAsync(DeploymentManifest.Decode(source.Deployment!).Workspace,
                                retirement, null, ct);
                            await catalog.HitLifecycleAsync("after-retirement-fence", ct);
                        }

                        break;
                    case WorkspaceLifecycleKind.Restore:
                        await RestoreRootsAsync(catalog, source, plan.Archive, restore, retirement, ct);
                        break;
                    case WorkspaceLifecycleKind.None:
                    default:
                        throw new InvalidDataException("Unknown Workspace lifecycle action.");
                }

                WorkspaceLifecycleReceipt receipt =
                    await catalog.CompleteLifecycleAsync(current, CancellationToken.None);
                if (kind == WorkspaceLifecycleKind.Restore)
                {
                    ClearOwnedCheckpoints(source.Destinations, restore, scope.Deployment);
                    await catalog.HitLifecycleAsync("after-checkpoint-release", CancellationToken.None);
                }

                return receipt;
            }, ct);
    }

    private static void CheckReplay(WorkspaceLifecycleRecord? prior, string sha)
    {
        if (prior is not null && prior.Intent.PlanSha256 != sha)
        {
            throw new InvalidOperationException("Workspace lifecycle operation UUID already binds another intent.");
        }
    }

    private static async Task<WorkspaceLifecyclePlan> CaptureAsync(WorkspaceCatalog catalog, WorkspaceGraphScope scope,
        WorkspaceGraphInspectionResult inspected, WorkspaceLifecycleStatus status, string archive, Guid operation,
        CancellationToken ct)
    {
        RequireStopped(inspected, retirement: false);
        catalog.RequireNoPendingCollection(scope.Workspace.Id);
        DeploymentManifest? deployment = scope.Deployment is null
            ? null
            : await DeploymentMaintenance.CaptureLifecycleDeploymentAsync(scope, ct);
        List<DeploymentStorageRoot> roots = [];
        if (deployment is not null)
        {
            roots.Add(new(deployment.Workspace, deployment.Entries));
            roots.AddRange(deployment.ExternalRoots);
        }

        foreach (WorkspaceStorageBinding binding in scope.Bindings)
        {
            if (roots.Any(root => WorkspaceStorageProbe.Contains(root.Path, binding.Domain.Location)))
            {
                if (deployment is null ||
                    !DeploymentMaintenance.IsLifecycleDeploymentBinding(deployment, binding.Domain))
                {
                    throw new NotSupportedException(
                        "A bound native store is outside the verified deployment contract: " + binding.Domain.Kind);
                }

                continue;
            }

            if (!CollectionPlanner.Supports(binding.Domain))
            {
                throw new NotSupportedException("Workspace storage has no independent archive and restore contract: " +
                                                binding.Domain.Schema);
            }

            roots.Add(await DeploymentMaintenance.CaptureLifecycleRootAsync(binding.Domain.Location, ct));
        }

        if (roots.Count == 0 || roots.Any(root => roots.Any(other =>
                !ReferenceEquals(other, root) && WorkspaceStorageProbe.Overlaps(root.Path, other.Path))))
        {
            throw new InvalidOperationException("Archive requires a nonempty independent set of native storage roots.");
        }

        ImmutableArray<DeploymentStorageRoot> ordered =
            [.. roots.OrderBy(static item => item.Path, StringComparer.Ordinal)];
        return new(WorkspaceLifecycleKind.Archive, scope.Catalog, scope.Workspace.Id, scope.Workspace.Revision,
            status.State, operation,
            archive, null, DeploymentMaintenance.LifecycleRuntime(), inspected.Retention!.Sha256,
            catalog.LifecycleHistoryDigest(scope.Workspace.Id, ct), scope.Workspace, OrderedBindings(scope),
            ordered, deployment?.Encode(), [], [.. ordered.Select(static item => item.Path)],
            catalog.ReadLifecycleEvidence(scope.Workspace.Id, ct));
    }

    private static void RequireStopped(WorkspaceGraphInspectionResult observation, bool retirement)
    {
        if (!observation.Graph.Complete || observation.Graph.Scope?.HasOpenSharedAuthority == true ||
            observation.Retention is not { } retention ||
            observation.Graph.Roots.Any(static root => root.Root.Protection is RetentionProtection.ActiveUsage
                or RetentionProtection.Recovery or RetentionProtection.Unresolved))
        {
            throw new InvalidOperationException(
                "Workspace archive or retirement requires complete stopped native authority.");
        }

        if (retirement)
        {
            RequireRetirable(retention);
        }
        else if (retention.Pins.Concat(retention.Leases).Any(static hold =>
                     hold.State is not (RetentionObligationState.Effective or RetentionObligationState.Released)))
        {
            throw new InvalidOperationException("Workspace has unresolved retention enforcement.");
        }
    }

    private static void RequireRetirable(WorkspaceRetentionSnapshot snapshot)
    {
        if (snapshot.Pins.Concat(snapshot.Leases).Any(static hold => hold.State != RetentionObligationState.Released))
        {
            throw new InvalidOperationException(
                "Workspace pins, leases or unresolved retention obligations block retirement.");
        }
    }

    private static void RequireSourceAuthority(WorkspaceCatalog catalog, WorkspaceGraphScope scope,
        WorkspaceLifecycleStatus current,
        WorkspaceLifecyclePlan source, string sha, CancellationToken ct)
    {
        if (!SamePlacements(scope, source) || source.Runtime != DeploymentMaintenance.LifecycleRuntime() ||
            !catalog.IsPublishedArchive(source.Workspace, sha) ||
            (scope.Workspace with { Revision = source.Revision }) != source.Descriptor ||
            catalog.LifecycleHistoryDigest(source.Workspace, ct) != source.History ||
            catalog.InspectRetention(source.Workspace, ct).Sha256 != source.Retention ||
            (current.State == WorkspaceLifecycleState.Retired
                ? current.RetirementArchiveSha256 != sha ||
                  current.Workspace.Revision.Value != checked(source.Revision.Value + 1)
                : current.Workspace.Revision != source.Revision))
        {
            throw new InvalidOperationException(
                "Archive differs from the original Workspace authority, revisions, placement or retention evidence.");
        }

        if (!catalog.ReadLifecycleEvidence(source.Workspace, ct).SequenceEqual(source.Evidence))
        {
            throw new InvalidDataException("The selected Workspace evidence inventory changed.");
        }

        catalog.RequireNoPendingCollection(source.Workspace);
        if (source.Deployment is { } manifest)
        {
            DeploymentMaintenance.RequireLifecycleDeploymentConfiguration(DeploymentManifest.Decode(manifest));
        }
    }

    private static bool SamePlacements(WorkspaceGraphScope scope, WorkspaceLifecyclePlan source) =>
        scope.Catalog == source.Catalog && scope.Workspace.Id == source.Workspace &&
        OrderedBindings(scope).SequenceEqual(source.Bindings) &&
        (source.Deployment is { } native
            ? DeploymentManifest.Decode(native).Workspace == scope.Deployment
            : scope.Deployment is null);

    private static void RequireActive(WorkspaceLifecycleStatus status)
    {
        if (status.State != WorkspaceLifecycleState.Active || status.PendingOperation is not null)
        {
            throw new InvalidOperationException("Workspace must be active with no pending lifecycle operation.");
        }
    }

    private static async Task PublishArchiveAsync(WorkspaceCatalog catalog, string evidencePath,
        WorkspaceLifecyclePlan plan, byte[] frame, string sha, CancellationToken ct)
    {
        if (!Directory.Exists(plan.Archive))
        {
            string stage = DeploymentMaintenance.CreateLifecycleStage(Path.GetDirectoryName(plan.Archive)!);
            try
            {
                await catalog.HitLifecycleAsync("after-stage", ct);
                for (int i = 0; i < plan.Roots.Length; i++)
                {
                    DeploymentStorageRoot root = plan.Roots[i];
                    await DeploymentMaintenance.CopyLifecycleRootAsync(root, root.Path, Payload(stage, i), ct);
                    await catalog.HitLifecycleAsync("after-copy", ct);
                }

                string payload = Path.Combine(stage, "evidence");
                _ = Directory.CreateDirectory(payload);
                foreach (WorkspaceLifecycleEvidence item in plan.Evidence)
                {
                    string input = WorkspaceStorageProbe.Canonical(Path.Combine(evidencePath, "blobs", item.Blob));
                    await DeploymentMaintenance.CopyLifecycleEvidenceAsync(input, Path.Combine(payload, item.Document),
                        ct);
                }

                DurableByteWriter.SyncDeploymentDirectory(payload);
                await DurableByteWriter.WriteAsync(Path.Combine(stage, WorkspaceLifecyclePlan.Manifest), frame, ct);
                _ = await VerifyArchiveAsync(stage, sha, ct);
                await catalog.HitLifecycleAsync("before-archive-publish", ct);
                DurableByteWriter.PublishNewDirectory(stage, plan.Archive);
                await catalog.HitLifecycleAsync("after-archive-publish", ct);
            }
            finally
            {
                if (Directory.Exists(stage))
                {
                    Directory.Delete(stage, recursive: true);
                }
            }
        }

        _ = await VerifyArchiveAsync(plan.Archive, sha, ct);
        DeploymentMaintenance.ConfirmLifecyclePublication(plan.Archive);
    }

    private static async Task RestoreRootsAsync(WorkspaceCatalog catalog, WorkspaceLifecyclePlan source, string archive,
        byte[] marker, byte[]? retired,
        CancellationToken ct)
    {
        string? deployment = source.Deployment is { } frame ? DeploymentManifest.Decode(frame).Workspace : null;
        foreach (DeploymentStorageRoot root in source.Roots)
        {
            await InstallCheckpointAsync(root.Path, marker, root.Path == deployment ? retired : null, ct);
        }

        await catalog.HitLifecycleAsync("after-restore-checkpoints", ct);
        foreach (DeploymentStorageRoot root in source.Roots.OrderBy(root => root.Path == deployment))
        {
            if (!Path.Exists(root.Path))
            {
                int position = source.Roots.IndexOf(root);
                await DeploymentMaintenance.RestoreLifecycleRootAsync(root, Payload(archive, position), ct);
                await catalog.HitLifecycleAsync("after-root-publish", ct);
            }
        }

        _ = await VerifyDestinationsAsync(source, allowMissing: false, ct);
        await catalog.HitLifecycleAsync("after-restore-verification", ct);
    }

    private static void RequireCheckpoints(WorkspaceLifecyclePlan source, byte[]? retired, byte[]? restore)
    {
        string? deployment = source.Deployment is { } frame ? DeploymentManifest.Decode(frame).Workspace : null;
        foreach (DeploymentStorageRoot root in source.Roots)
        {
            string path = WorkspaceStorageProbe.Canonical(DeploymentStorageLease.Checkpoint(root.Path));
            if (Path.Exists(path) && !Matches(path, restore) && !(root.Path == deployment && Matches(path, retired)))
            {
                throw new InvalidOperationException(
                    "An unrelated native maintenance checkpoint blocks Workspace lifecycle.");
            }
        }
    }

    private static async Task InstallCheckpointAsync(string path, byte[] frame, byte[]? replace, CancellationToken ct)
    {
        string checkpoint = WorkspaceStorageProbe.Canonical(DeploymentStorageLease.Checkpoint(path));
        _ = WorkspaceStorageProbe.Canonical(checkpoint + ".tmp");
        if (Path.Exists(checkpoint) && !Matches(checkpoint, frame) && !Matches(checkpoint, replace))
        {
            throw new InvalidOperationException(
                "Workspace lifecycle cannot replace an unrelated maintenance checkpoint.");
        }

        if (!Matches(checkpoint, frame))
        {
            await DurableByteWriter.WriteAsync(checkpoint, frame, ct);
        }
    }

    private static void ClearOwnedCheckpoints(ImmutableArray<string> destinations, byte[] frame, string? deployment)
    {
        foreach (string destination in destinations.OrderBy(path => path == deployment))
        {
            string path = WorkspaceStorageProbe.Canonical(DeploymentStorageLease.Checkpoint(destination));
            if (Matches(path, frame))
            {
                File.Delete(path);
                DurableByteWriter.SyncDeploymentDirectory(Path.GetDirectoryName(path)!);
            }
        }
    }

    private static bool Matches(string path, byte[]? frame) => frame is not null && Path.Exists(path) &&
                                                               DeploymentStorageLease.CheckpointMatches(path, frame);

    private static byte[] RetirementMarker(WorkspaceLifecyclePlan source, string sha) =>
        System.Text.Encoding.ASCII.GetBytes("cmwf-workspace-retired-v1/" + WorkspaceIdentity.Encode(source.Catalog) +
                                            "/" +
                                            WorkspaceIdentity.Encode(source.Workspace.Value) + "/" + sha);

    private static byte[] RestoreMarker(string sha) =>
        System.Text.Encoding.ASCII.GetBytes("cmwf-workspace-restore-v1/" + sha);

    private static async Task<ImmutableArray<string>> VerifyDestinationsAsync(WorkspaceLifecyclePlan source,
        bool allowMissing, CancellationToken ct)
    {
        ImmutableArray<string>.Builder absent = ImmutableArray.CreateBuilder<string>();
        foreach (DeploymentStorageRoot root in source.Roots)
        {
            _ = WorkspaceStorageProbe.Canonical(root.Path);
            if (allowMissing && !Path.Exists(root.Path))
            {
                absent.Add(root.Path);
            }
            else
            {
                await DeploymentMaintenance.VerifyLifecycleRootAsync(root, root.Path, ct);
            }
        }

        return absent.ToImmutable();
    }

    public static async Task<LifecycleArchiveVerification> VerifyAsync(string path, string sha, CancellationToken ct = default)
    {
        WorkspaceLifecyclePlan archive = await VerifyArchiveAsync(WorkspaceStorageProbe.Canonical(path), sha, ct);
        return new(archive.Operation, archive.Workspace, archive.Revision, sha, archive.Runtime,
            archive.Runtime == DeploymentMaintenance.LifecycleRuntime(), archive.Roots.Length,
            archive.Roots.Sum(static root => root.Entries.Sum(static entry => entry.Length)));
    }

    private static async Task<WorkspaceLifecyclePlan> VerifyArchiveAsync(string path, string sha, CancellationToken ct)
    {
        WorkspaceLifecyclePlan source =
            WorkspaceLifecyclePlan.Decode(await ReadFrameAsync(Path.Combine(path, WorkspaceLifecyclePlan.Manifest), sha,
                ct));
        if (source.Kind != WorkspaceLifecycleKind.Archive ||
            Directory.EnumerateFileSystemEntries(path).Count() != source.Roots.Length + 2)
        {
            throw new InvalidDataException("Workspace archive manifest or payload set is incomplete.");
        }

        string? deployment = null;
        if (source.Deployment is { } frame)
        {
            DeploymentManifest manifest = DeploymentManifest.Decode(frame);
            deployment = manifest.Workspace;
            int index = Enumerable.Range(0, source.Roots.Length)
                .FirstOrDefault(i => source.Roots[i].Path == manifest.Workspace, -1);
            if (index < 0 || !source.Roots[index].Entries.SequenceEqual(manifest.Entries))
            {
                throw new InvalidDataException(
                    "Workspace archive deployment inventory differs from its native manifest.");
            }

            DeploymentMaintenance.VerifyLifecycleDeploymentPayload(manifest,
                WorkspaceStorageProbe.Canonical(Payload(path, index)));
            foreach (DeploymentStorageRoot external in manifest.ExternalRoots)
            {
                if (!source.Roots.Any(root =>
                        root.Path == external.Path && root.Entries.SequenceEqual(external.Entries)))
                {
                    throw new InvalidDataException("An archived deployment companion differs from its manifest.");
                }
            }
        }

        for (int i = 0; i < source.Roots.Length; i++)
        {
            DeploymentStorageRoot root = source.Roots[i];
            string payload = WorkspaceStorageProbe.Canonical(Payload(path, i));
            await DeploymentMaintenance.VerifyLifecycleRootAsync(root, payload, ct);
            if (source.Bindings.FirstOrDefault(binding =>
                        binding.Domain.Location == root.Path && CollectionPlanner.Supports(binding.Domain)) is
                { } standalone &&
                root.Path != deployment)
            {
                if (root.Entries.Any(static file => file.Path.StartsWith("blobs/", StringComparison.Ordinal) &&
                                                    (file.Directory || file.Path[6..] != file.Sha256)))
                {
                    throw new InvalidDataException("Archived native blob names disagree with their stored content.");
                }

                await DocumentStore.VerifyLifecyclePayloadAsync(standalone.Domain, payload, ct);
            }
        }

        string evidence = WorkspaceStorageProbe.Canonical(Path.Combine(path, "evidence"));
        if (Directory.EnumerateFileSystemEntries(evidence).Count() != source.Evidence.Length)
        {
            throw new InvalidDataException("Archive contains an unexpected set of immutable evidence files.");
        }

        foreach (WorkspaceLifecycleEvidence item in source.Evidence)
        {
            await DocumentStore.VerifyLifecycleEvidenceAsync(item,
                WorkspaceStorageProbe.Canonical(Path.Combine(evidence, item.Document)), ct);
        }

        return source;
    }

    internal static async Task<byte[]> ReadFrameAsync(string file, string sha, CancellationToken ct)
    {
        string path = WorkspaceStorageProbe.Canonical(file);
        DeploymentStorageFile.RequireRegular(path);
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 8 or > WorkspaceCatalog.MaximumLifecycleFrame)
        {
            throw new InvalidDataException("Workspace lifecycle frame exceeds its size budget.");
        }

        byte[] frame = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(frame, ct);
        return WorkspaceIdentity.Digest(frame) == WorkspaceIdentity.RequireDigest(sha)
            ? frame
            : throw new InvalidDataException("Workspace lifecycle frame differs from the reviewed digest.");
    }

    private static async Task<LifecyclePlanProjection> WritePlanAsync(WorkspaceCatalog catalog, string path,
        WorkspaceLifecyclePlan plan, CancellationToken ct)
    {
        string destination = WorkspaceStorageProbe.Canonical(path);
        RequireOutput(catalog, destination);
        if (WorkspaceStorageProbe.Overlaps(plan.Archive, destination))
        {
            throw new InvalidOperationException("The plan file must be outside the archive directory.");
        }

        byte[] frame = plan.Encode();
        string stage = destination + "." + Guid.NewGuid().ToString("N") + ".stage";
        try
        {
            await DurableByteWriter.WriteAsync(stage, frame, ct);
            DurableByteWriter.PublishNewFile(stage, destination);
        }
        finally
        {
            File.Delete(stage);
            File.Delete(stage + ".tmp");
        }

        return new(plan.Kind, plan.Operation, plan.Workspace, plan.Revision, destination,
            WorkspaceIdentity.Digest(frame), plan.Archive, plan.Bindings, plan.Vacant);
    }

    private static void RequireOutput(WorkspaceCatalog catalog, string path)
    {
        catalog.RequireLifecycleExternalPath(path);
        if (!Directory.Exists(Path.GetDirectoryName(path)) || Path.Exists(path))
        {
            throw new IOException("Workspace lifecycle requires a vacant path in an existing output directory.");
        }
    }

    private static string Payload(string archive, int index) =>
        Path.Combine(archive, "root-" + index.ToString(CultureInfo.InvariantCulture));

    private static ImmutableArray<WorkspaceStorageBinding> OrderedBindings(WorkspaceGraphScope scope) =>
        [.. scope.Bindings.OrderBy(static binding => binding.Id.Value)];
}

public sealed record LifecycleDomainCapability(WorkspaceStorageDomain Domain, string ArchiveCapability);

public sealed record LifecycleCapabilities(
    WorkspaceDescriptor Workspace,
    string? Deployment,
    ImmutableArray<LifecycleDomainCapability> Domains);

public sealed record LifecyclePlanProjection(
    WorkspaceLifecycleKind Kind,
    Guid Operation,
    WorkspaceId Workspace,
    WorkspaceRevision Revision,
    string Path,
    string Sha256,
    string Archive,
    ImmutableArray<WorkspaceStorageBinding> Bindings,
    ImmutableArray<string> VacantDestinations);

public sealed record LifecycleArchiveVerification(
    Guid Archive,
    WorkspaceId Workspace,
    WorkspaceRevision Revision,
    string Sha256,
    string Runtime,
    bool MatchingRuntime,
    int Roots,
    long Bytes);