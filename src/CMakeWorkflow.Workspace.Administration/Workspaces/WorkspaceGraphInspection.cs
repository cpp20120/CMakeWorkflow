using CMakeWorkflow.Execution.Persistence;
using System.Collections.Immutable;
using System.Globalization;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Developer.Workspaces;

internal sealed record WorkspaceGraphInspectionResult(
    WorkspaceGraphScope Scope,
    ResourceGraphResult Graph,
    WorkspaceRetentionSnapshot? Retention);

internal static partial class WorkspaceGraphInspection
{
    internal static Task<WorkspaceGraphInspectionResult> InspectAsync(WorkspaceCatalog catalog, WorkspaceId id,
        ResourceIdentity? root, bool offline, ResourceGraphOptions options, CancellationToken ct) =>
        InspectSelectionAsync(catalog, [id], root, offline, inventory: false, options, ct);

    internal static Task<WorkspaceGraphInspectionResult> InspectInventoryAsync(WorkspaceCatalog catalog,
        ImmutableArray<WorkspaceId> ids,
        bool offline, ResourceGraphOptions options, CancellationToken ct,
        Action<WorkspaceGraphInspectionResult>? coordinated = null) =>
        InspectSelectionAsync(catalog, ids, null, offline, inventory: true, options, ct, coordinated);

    internal static Task<WorkspaceGraphInspectionResult> InspectFencedCollectionAsync(WorkspaceCatalog catalog,
        ImmutableArray<WorkspaceId> ids,
        ResourceGraphOptions options, CollectionExecutionFence? fence,
        Func<WorkspaceGraphInspectionResult, Task> coordinated,
        CancellationToken ct) => InspectSelectionAsync(catalog, ids, null, offline: true, inventory: true, options, ct,
        callback: coordinated, fence: fence);

    internal static async Task<T> WithLifecycleBoundaryAsync<T>(WorkspaceCatalog catalog, WorkspaceId id,
        bool restoring, bool inventory,
        Func<WorkspaceGraphScope, WorkspaceGraphInspectionResult?, Task<T>> action, CancellationToken ct)
    {
        Selection selection = ReadSelection(catalog, [id]);
        using InspectionLeases leases = new();
        leases.Hold(catalog, selection, null, ct, restoring);
        Selection current = ReadSelection(catalog, [id]);
        if (!selection.SameBoundary(current))
        {
            throw new InvalidOperationException("Workspace lifecycle boundary changed while acquiring offline leases.");
        }

        WorkspaceGraphInspectionResult? graph = inventory
            ? await ScanAsync(catalog, current, null, GraphConsistency.Offline, inventory: true, new(100_000, 400_000),
                ct)
            : null;
        return await action(current.Workspaces[0], graph);
    }

    private static async Task<WorkspaceGraphInspectionResult> InspectSelectionAsync(WorkspaceCatalog catalog,
        ImmutableArray<WorkspaceId> ids,
        ResourceIdentity? root, bool offline, bool inventory, ResourceGraphOptions options, CancellationToken ct,
        Action<WorkspaceGraphInspectionResult>? coordinated = null,
        Func<WorkspaceGraphInspectionResult, Task>? callback = null,
        CollectionExecutionFence? fence = null)
    {
        Selection selection = ReadSelection(catalog, ids);
        if (!offline)
        {
            return await ScanAsync(catalog, selection, root, GraphConsistency.BestEffort, inventory, options, ct);
        }

        ReferenceGap? failure = null;
        using (InspectionLeases leases = new())
        {
            try
            {
                leases.Hold(catalog, selection, fence, ct);
                Selection current = ReadSelection(catalog, ids);
                if (!selection.SameBoundary(current))
                {
                    failure = new("coordination", ReferenceCoverage.Inconsistent,
                        "Workspace revisions or bindings changed while taking offline leases.");
                }
                else
                {
                    fence?.RecoverNativeJournals(current.Domains);
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException
                                              or UnauthorizedAccessException)
            {
                failure = new("coordination", ReferenceCoverage.Unavailable, error.Message.ReplaceLineEndings(" "));
            }

            if (failure is null)
            {
                WorkspaceGraphInspectionResult coordinatedResult = await ScanAsync(catalog, selection, root,
                    GraphConsistency.Offline, inventory, options, ct, fence);
                coordinated?.Invoke(coordinatedResult);
                if (callback is not null)
                {
                    await callback(coordinatedResult);
                }

                return coordinatedResult;
            }
        }

        if (inventory)
        {
            selection = selection with { Gaps = selection.Gaps.Add(failure) };
        }

        WorkspaceGraphInspectionResult observed = await ScanAsync(catalog, selection, root, GraphConsistency.BestEffort,
            inventory, options, ct);
        ResourceGraphResult graph = observed.Graph with
        {
            Diagnostics = observed.Graph.Diagnostics.Insert(0, new(
                failure.Coverage == ReferenceCoverage.Inconsistent
                    ? GraphProblem.InconsistentSnapshot
                    : GraphProblem.Uncoordinated,
                "Offline coordination refused: " + failure.Detail))
        };
        return observed with { Graph = graph };
    }

    private static Selection ReadSelection(WorkspaceCatalog catalog, ImmutableArray<WorkspaceId> ids)
    {
        if (ids.IsDefaultOrEmpty || ids.Length > 128 || ids.Distinct().Count() != ids.Length)
        {
            throw new ArgumentException("Select between one and 128 distinct Workspace IDs.", nameof(ids));
        }

        (ImmutableArray<WorkspaceGraphScope> scopes, ImmutableArray<ReferenceGap> gaps) =
            catalog.ReadGraphSelection([.. ids.OrderBy(static id => id.Value)]);
        WorkspaceStorageBinding[] domains =
        [
            .. scopes.SelectMany(static scope => scope.Bindings)
                .DistinctBy(static binding => binding.Domain.Id).OrderBy(static binding => binding.Domain.Id.Value)
                .Take(511)
        ];
        bool limited = domains.Length > 510 || scopes.Any(static scope => scope.BindingsTruncated);
        if (limited)
        {
            gaps = gaps.Add(new("scope-budget", ReferenceCoverage.Limited,
                "The selected Workspaces exceed the graph domain limit."));
        }

        return new(scopes, [.. domains.Take(510).Select(static binding => binding.Domain)], gaps, limited);
    }

    private static async Task<WorkspaceGraphInspectionResult> ScanAsync(WorkspaceCatalog catalog, Selection selection,
        ResourceIdentity? root,
        GraphConsistency consistency, bool inventory, ResourceGraphOptions options, CancellationToken ct,
        CollectionExecutionFence? fence = null)
    {
        ImmutableArray<WorkspaceStorageBinding> routes =
        [
            .. selection.Workspaces.SelectMany(static workspace => workspace.Bindings)
                .DistinctBy(static binding => binding.Domain.Id)
        ];
        WorkspaceGraphScope scope = Route(selection.Workspaces[0]);
        WorkspaceRetentionSnapshot? retention = null;
        ReferenceGap? retentionGap = null;
        try
        {
            retention = catalog.ReadRetentionAuthority(
                [.. selection.Workspaces.Select(static item => item.Workspace.Id)],
                options.MaxResources, options.MaxReadBytes, ct);
        }
        catch (GraphLimitException error)
        {
            retentionGap = new("workspace-retention-inventory", ReferenceCoverage.Limited, error.Message);
        }
        catch (InvalidDataException error)
        {
            retentionGap = new("workspace-retention-inventory", ReferenceCoverage.Corrupt,
                error.Message.ReplaceLineEndings(" "));
        }

        IResourceReferenceProvider[] providers =
        [
            new Provider("workspace.catalog", scope.CatalogDomain,
                retention is null ? "workspace-catalog-1" : "workspace-catalog-2", "Catalog SQLite revision snapshot",
                (writer, token) =>
                {
                    foreach (WorkspaceGraphScope workspace in selection.Workspaces)
                    {
                        token.ThrowIfCancellationRequested();
                        catalog.ReadGraphReferences(workspace, writer);
                    }

                    if (inventory)
                    {
                        writer.CompleteKind(ResourceKind.Workspace);
                        writer.CompleteKind(ResourceKind.WorkspaceMutation);
                    }

                    if (retention is not null)
                    {
                        WorkspaceCatalog.ProjectRetentionRoots(retention, scope.CatalogDomain, writer);
                    }

                    if (retentionGap is not null)
                    {
                        writer.ReportGap(retentionGap.Family, retentionGap.Coverage, retentionGap.Detail);
                    }

                    writer.CompleteReferences();
                    writer.CompleteRoots();
                    return ValueTask.CompletedTask;
                }),
            new Provider("workspace.evidence", scope.EvidenceDomain, "document-catalog-13",
                "Workspace evidence deployment lease",
                (writer, token) => ReadEvidenceAsync(scope, writer, consistency, token)),
            .. selection.Domains.Select(domain => new Provider(ProviderName(domain.Kind), domain.Id, domain.Schema,
                Boundary(domain.Kind),
                (writer, token) =>
                    ReadDomainAsync(Route(selection.Owner(domain)), domain, writer, consistency, fence, token)))
        ];
        ResourceGraphResult result = inventory
            ? await ResourceGraphResolver.ObserveAsync(
                selection.Contract(providers) with { RetentionAuthoritySha256 = retention?.Sha256 },
                providers, consistency, options, ct)
            : await ResourceGraphResolver.InspectAsync(root ?? scope.Root, providers, consistency, options, ct);
        return new(scope, result, retention);

        WorkspaceGraphScope Route(WorkspaceGraphScope owner) =>
            owner with { Bindings = routes, Peers = selection.Workspaces };
    }

    private sealed record Selection(
        ImmutableArray<WorkspaceGraphScope> Workspaces,
        ImmutableArray<WorkspaceStorageDomain> Domains,
        ImmutableArray<ReferenceGap> Gaps,
        bool Limited)
    {
        internal WorkspaceGraphScope Owner(WorkspaceStorageDomain domain) =>
            Workspaces.First(workspace => workspace.Bindings.Any(binding => binding.Domain.Id == domain.Id));

        internal GraphInspectionScope Contract(IReadOnlyCollection<IResourceReferenceProvider> providers) =>
            new(Workspaces[0].Catalog, [.. Workspaces.Select(static scope => scope.Workspace)],
                [.. Workspaces.SelectMany(static scope => scope.Bindings)],
                [.. providers.Select(static provider => provider.Domain)],
                Gaps, Domains.Any(static domain => domain.Mode == WorkspaceStorageMode.Shared))
            {
                Deployments =
                [
                    .. Workspaces.Where(static scope => scope.Deployment is not null && scope.LegacyId is not null)
                        .Select(static scope =>
                            new GraphDeploymentObservation(scope.Workspace.Id, scope.Deployment!, scope.LegacyId!))
                ]
            };

        internal bool SameBoundary(Selection other) => Workspaces.Length == other.Workspaces.Length &&
                                                       Workspaces.Zip(other.Workspaces).All(static pair =>
                                                           pair.First.Catalog == pair.Second.Catalog &&
                                                           pair.First.Workspace == pair.Second.Workspace &&
                                                           pair.First.Deployment == pair.Second.Deployment &&
                                                           pair.First.LegacyId == pair.Second.LegacyId &&
                                                           pair.First.BindingsTruncated ==
                                                           pair.Second.BindingsTruncated &&
                                                           pair.First.Bindings.SequenceEqual(pair.Second.Bindings)) &&
                                                       Gaps.SequenceEqual(other.Gaps);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1308:Normalize strings to uppercase",
        Justification = "Preserve the lowercase provider identity used in graph observations.")]
    private static string ProviderName(WorkspaceStorageKind kind) => "storage." + kind.ToString().ToLowerInvariant();

    private static string Boundary(WorkspaceStorageKind kind) => kind switch
    {
        WorkspaceStorageKind.ExecutionLedger => "Host workspace deployment lease and adopted native ledger",
        WorkspaceStorageKind.Pipeline => "Pipeline ledger deployment lease and separate document namespace",
        WorkspaceStorageKind.Controller => "Experiment root deployment lease and native plan readers",
        WorkspaceStorageKind.Campaign => "Registered campaign evidence Document Store namespace",
        WorkspaceStorageKind.None or WorkspaceStorageKind.DocumentStore or WorkspaceStorageKind.IndexedCas
            or WorkspaceStorageKind.Lore or
            WorkspaceStorageKind.ManagedTooling or WorkspaceStorageKind.EnvironmentState
            or WorkspaceStorageKind.History =>
            "Registered physical domain deployment lease",
        _ => "Unrecognized deployment boundary"
    };

    private static async ValueTask ReadEvidenceAsync(WorkspaceGraphScope scope, ResourceGraphWriter writer,
        GraphConsistency consistency, CancellationToken ct)
    {
        using FileStream? local = consistency == GraphConsistency.BestEffort ? OpenPhysical(scope.EvidencePath) : null;
        await ReadDocumentStoreAsync(scope, scope.EvidenceDomain, scope.EvidencePath,
            CatalogVersion("document-catalog-13"), writer, ct);
    }

    private static async ValueTask ReadDomainAsync(WorkspaceGraphScope scope, WorkspaceStorageDomain domain,
        ResourceGraphWriter writer,
        GraphConsistency consistency, CollectionExecutionFence? fence, CancellationToken ct)
    {
        using FileStream? local = consistency == GraphConsistency.BestEffort
            ? OpenDomain(scope, domain)
            : null;
        ReadOnlyMemory<byte> owned = fence?.At(domain.Location) ?? ReadOnlyMemory<byte>.Empty;
        DeploymentStorageLease.RequireAvailable(domain.Location, owned.Span);
        try
        {
            if (domain.Kind is not (WorkspaceStorageKind.ManagedTooling or WorkspaceStorageKind.Controller))
            {
                WorkspaceStorageProbe.Require(domain, owned.Span);
            }
        }
        catch (InvalidDataException error)
        {
            writer.ReportGap("schema", ReferenceCoverage.Unsupported, error.Message.ReplaceLineEndings(" "));
            return;
        }

        writer.AddResource(GraphReferences.DomainRoot(domain.Id));
        writer.CompleteKind(ResourceKind.StorageDomain);
        switch (domain.Kind)
        {
            case WorkspaceStorageKind.ExecutionLedger:
                ReadOperations(scope, domain, writer, ct);
                break;
            case WorkspaceStorageKind.DocumentStore:
            case WorkspaceStorageKind.Campaign:
                await ReadDocumentStoreAsync(scope, domain.Id, domain.Location, CatalogVersion(domain.Schema), writer,
                    ct);
                if ((domain.Capabilities & WorkspaceStorageCapabilities.IndexedContent) != 0)
                {
                    await ReadIndexedCasAsync(scope, domain, writer, enumerateBlobs: false, ct);
                }

                break;
            case WorkspaceStorageKind.IndexedCas:
                await ReadIndexedCasAsync(scope, domain, writer, enumerateBlobs: true, ct);
                break;
            case WorkspaceStorageKind.Lore:
                await ReadLoreAsync(domain, writer, ct);
                break;
            case WorkspaceStorageKind.ManagedTooling:
                await ReadToolingAsync(domain, writer, ct);
                break;
            case WorkspaceStorageKind.EnvironmentState:
                await ReadEnvironmentStateAsync(domain, writer, ct);
                break;
            case WorkspaceStorageKind.History:
                ReadHistory(scope, domain, writer, ct);
                break;
            case WorkspaceStorageKind.Pipeline:
                ReadPipeline(scope, domain, writer, ct);
                break;
            case WorkspaceStorageKind.Controller:
                await ReadControllerAsync(domain, writer, ct);
                break;
            case WorkspaceStorageKind.None:
            default:
                throw new NotSupportedException("No graph provider for the registered domain.");
        }
    }

    private static int CatalogVersion(string schema) =>
        int.Parse(schema.AsSpan("document-catalog-".Length), NumberStyles.None, CultureInfo.InvariantCulture);

    private static ResourceTarget Target(WorkspaceGraphScope scope, WorkspaceStorageKind storage, ResourceKind kind,
        string id, string hint,
        string? placement = null)
    {
        string? canonical = placement is null ? null : WorkspaceStorageProbe.Normalize(placement);
        WorkspaceStorageBinding[] matching =
        [
            .. scope.Bindings.Where(item =>
                (item.Domain.Kind == storage ||
                 (kind == ResourceKind.CampaignCorpus && item.Domain.Kind == WorkspaceStorageKind.DocumentStore &&
                  item.Domain.Capabilities.HasFlag(WorkspaceStorageCapabilities.Corpus))) && (canonical is null ||
                    string.Equals(item.Domain.Location, canonical, StringComparison.OrdinalIgnoreCase))).Take(2)
        ];
        return new(matching.Length == 1 ? matching[0].Domain.Id : null, kind, id, matching.Length == 1 ? null : hint);
    }

    private static ResourceTarget OperationTarget(WorkspaceGraphScope scope, string legacy, string operation,
        string hint) =>
        scope.Peers.FirstOrDefault(peer => peer.LegacyId == legacy)?.Deployment is { } deployment
            ? Target(scope, WorkspaceStorageKind.ExecutionLedger, ResourceKind.Operation, operation, hint,
                WorkflowLedgerPath.Resolve(deployment))
            : new(null, ResourceKind.Operation, operation, hint);

    private static FileStream OpenDomain(WorkspaceGraphScope scope, WorkspaceStorageDomain domain) =>
        domain.Kind == WorkspaceStorageKind.ExecutionLedger && scope.Deployment is { } path
            ? OpenDeployment(path)
            : OpenPhysical(domain.Location);

    private static FileStream OpenDeployment(string path) =>
        Directory.Exists(WorkspaceStorageProbe.Canonical(Path.Combine(path, ".cmakeworkflow")))
            ? WorkspaceDeploymentLease.Open(path, exclusive: true)
            : throw new DirectoryNotFoundException("Adopted deployment metadata is absent.");

    private static FileStream OpenPhysical(string path)
    {
        _ = WorkspaceStorageProbe.Canonical(path);
        return Path.Exists(path)
            ? DeploymentStorageLease.Open(path, exclusive: true)
            : throw new FileNotFoundException("Registered graph namespace is absent.", path);
    }

    private sealed class InspectionLeases : IDisposable
    {
        private readonly List<FileStream> held = [];

        internal void Hold(WorkspaceCatalog catalog, Selection selection, CollectionExecutionFence? fence,
            CancellationToken ct, bool restoring = false)
        {
            if (selection.Limited)
            {
                throw new InvalidOperationException("The Workspace exceeds the coordinated graph domain limit.");
            }

            foreach (string deployment in selection.Workspaces.Select(static item => item.Deployment).OfType<string>()
                         .Distinct().Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (restoring)
                {
                    RequireLifecycleParent(deployment);
                    held.Add(DeploymentStorageLease.Open(deployment, exclusive: true, restoring: true));
                    if (Directory.Exists(WorkspaceStorageProbe.Canonical(Path.Combine(deployment, ".cmakeworkflow"))))
                    {
                        held.Add(WorkspaceDeploymentLease.Open(deployment, exclusive: true, restoring: true));
                    }
                }
                else
                {
                    held.Add(OpenDeployment(deployment));
                }
            }

            foreach (string path in selection.Domains
                         .Where(static item => item.Kind != WorkspaceStorageKind.ExecutionLedger)
                         .Select(static item => item.Location).Distinct(StringComparer.Ordinal)
                         .Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (restoring)
                {
                    string? deployment = selection.Workspaces[0].Deployment;
                    if (deployment is null || !WorkspaceStorageProbe.Contains(deployment, path) ||
                        Directory.Exists(deployment))
                    {
                        RequireLifecycleParent(path);
                        held.Add(DeploymentStorageLease.Open(path, exclusive: true, restoring: true));
                    }
                }
                else
                {
                    ReadOnlyMemory<byte> owned = fence?.At(path) ?? ReadOnlyMemory<byte>.Empty;
                    held.Add(owned.IsEmpty ? OpenPhysical(path) : OpenRecoveryPhysical(path, owned));
                }
            }

            held.Add(OpenPhysical(catalog.DirectoryPath));
            held.Add(OpenPhysical(selection.Workspaces[0].EvidencePath));
        }

        private static void RequireLifecycleParent(string path)
        {
            _ = WorkspaceStorageProbe.Canonical(path);
            if (!Directory.Exists(Path.GetDirectoryName(path)))
            {
                throw new DirectoryNotFoundException("The original native storage parent is unavailable: " + path);
            }
        }

        private static FileStream OpenRecoveryPhysical(string path, ReadOnlyMemory<byte> owned)
        {
            _ = WorkspaceStorageProbe.Canonical(path);
            if (!Path.Exists(path))
            {
                throw new FileNotFoundException("Registered graph namespace is absent.", path);
            }

            FileStream? lease = null;
            try
            {
                lease = DeploymentStorageLease.Open(path, exclusive: true, restoring: true);
                DeploymentStorageLease.RequireAvailable(path, owned.Span);
                FileStream result = lease;
                lease = null;
                return result;
            }
            finally
            {
                lease?.Dispose();
            }
        }

        public void Dispose()
        {
            for (int i = held.Count - 1; i >= 0; i--)
            {
                held[i].Dispose();
            }
        }
    }

    private sealed class Provider(
        string id,
        StorageDomainId domain,
        string schema,
        string boundary,
        Func<ResourceGraphWriter, CancellationToken, ValueTask> read) : IResourceReferenceProvider
    {
        public ReferenceProviderId Id { get; } = new(id);
        public StorageDomainId Domain => domain;
        public string Schema => schema;
        public string ConsistencyBoundary => boundary;

        public ValueTask EnumerateAsync(ResourceGraphWriter writer, CancellationToken cancellationToken) =>
            read(writer, cancellationToken);
    }
}