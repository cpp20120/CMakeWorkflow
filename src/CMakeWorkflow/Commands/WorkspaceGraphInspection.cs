using System.Globalization;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Commands;

internal sealed record WorkspaceGraphInspectionResult(WorkspaceGraphScope Scope, ResourceGraphResult Graph);

internal static partial class WorkspaceGraphInspection
{
    internal static async Task<WorkspaceGraphInspectionResult> InspectAsync(WorkspaceCatalog catalog, WorkspaceId id,
        ResourceIdentity? root, bool offline, ResourceGraphOptions options, CancellationToken ct)
    {
        WorkspaceGraphScope scope = catalog.ReadGraphScope(id);
        if (!offline)
        {
            return await ScanAsync(catalog, scope, root, GraphConsistency.BestEffort, options, ct);
        }

        string? failure = null;
        using (InspectionLeases leases = new())
        {
            try
            {
                leases.Hold(catalog, scope, ct);
                WorkspaceGraphScope current = catalog.ReadGraphScope(id);
                if (current.Catalog != scope.Catalog || current.Workspace != scope.Workspace ||
                    current.Deployment != scope.Deployment || current.LegacyId != scope.LegacyId || !current.Bindings.SequenceEqual(scope.Bindings))
                {
                    throw new InvalidOperationException("The Workspace scope changed while taking offline leases.");
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
            {
                failure = error.Message;
            }

            if (failure is null)
            {
                return await ScanAsync(catalog, scope, root, GraphConsistency.Offline, options, ct);
            }
        }

        WorkspaceGraphInspectionResult observed = await ScanAsync(catalog, scope, root, GraphConsistency.BestEffort, options, ct);
        ResourceGraphResult graph = observed.Graph with
        {
            Diagnostics = observed.Graph.Diagnostics.Insert(0, new(GraphProblem.Unverified, "Offline coordination refused: " + failure))
        };
        return observed with { Graph = graph };
    }

    private static async Task<WorkspaceGraphInspectionResult> ScanAsync(WorkspaceCatalog catalog, WorkspaceGraphScope scope, ResourceIdentity? root,
        GraphConsistency consistency, ResourceGraphOptions options, CancellationToken ct)
    {
        IResourceReferenceProvider[] providers =
        [
            new Provider("workspace.catalog", scope.CatalogDomain, "workspace-catalog-1", "Catalog SQLite revision snapshot",
                (writer, _) =>
                {
                    catalog.ReadGraphReferences(scope, writer);
                    return ValueTask.CompletedTask;
                }),
            new Provider("workspace.evidence", scope.EvidenceDomain, "document-catalog-13", "Workspace evidence deployment lease",
                (writer, token) => ReadEvidenceAsync(scope, writer, consistency, token)),
            .. scope.Bindings.Select(binding => new Provider(ProviderName(binding.Domain.Kind), binding.Domain.Id, binding.Domain.Schema,
                Boundary(binding.Domain.Kind), (writer, token) => ReadDomainAsync(scope, binding.Domain, writer, consistency, token)))
        ];
        ResourceGraphResult result = await ResourceGraphResolver.InspectAsync(root ?? scope.Root, providers, consistency, options, ct);
        return new(scope, result);
    }

    private static string ProviderName(WorkspaceStorageKind kind) => "storage." + kind.ToString().ToLowerInvariant();

    private static string Boundary(WorkspaceStorageKind kind) => kind switch
    {
        WorkspaceStorageKind.ExecutionLedger => "Host workspace deployment lease and adopted native ledger",
        WorkspaceStorageKind.Pipeline => "Pipeline ledger deployment lease and separate document namespace",
        WorkspaceStorageKind.Controller => "Experiment root deployment lease and native plan readers",
        WorkspaceStorageKind.Campaign => "Registered campaign evidence Document Store namespace",
        WorkspaceStorageKind.None or WorkspaceStorageKind.DocumentStore or WorkspaceStorageKind.IndexedCas or WorkspaceStorageKind.Lore or
            WorkspaceStorageKind.ManagedTooling or WorkspaceStorageKind.EnvironmentState or WorkspaceStorageKind.History =>
            "Registered physical domain deployment lease",
        _ => "Unrecognized deployment boundary"
    };

    private static async ValueTask ReadEvidenceAsync(WorkspaceGraphScope scope, ResourceGraphWriter writer,
        GraphConsistency consistency, CancellationToken ct)
    {
        using FileStream? local = consistency == GraphConsistency.BestEffort ? OpenPhysical(scope.EvidencePath) : null;
        await ReadDocumentStoreAsync(scope, scope.EvidenceDomain, scope.EvidencePath, CatalogVersion("document-catalog-13"), writer, ct);
    }

    private static async ValueTask ReadDomainAsync(WorkspaceGraphScope scope, WorkspaceStorageDomain domain, ResourceGraphWriter writer,
        GraphConsistency consistency, CancellationToken ct)
    {
        using FileStream? local = consistency == GraphConsistency.BestEffort
            ? OpenDomain(scope, domain) : null;
        DeploymentStorageLease.RequireAvailable(domain.Location);
        try
        {
            if (domain.Kind is not (WorkspaceStorageKind.ManagedTooling or WorkspaceStorageKind.Controller))
            {
                WorkspaceStorageProbe.Require(domain);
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
                await ReadDocumentStoreAsync(scope, domain.Id, domain.Location, CatalogVersion(domain.Schema), writer, ct);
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

    private static ResourceTarget Target(WorkspaceGraphScope scope, WorkspaceStorageKind storage, ResourceKind kind, string id, string hint,
        string? placement = null)
    {
        string? canonical = placement is null ? null : WorkspaceStorageProbe.Normalize(placement);
        WorkspaceStorageBinding[] matching = [.. scope.Bindings.Where(item =>
            (item.Domain.Kind == storage || (kind == ResourceKind.CampaignCorpus && item.Domain.Kind == WorkspaceStorageKind.DocumentStore &&
                item.Domain.Capabilities.HasFlag(WorkspaceStorageCapabilities.Corpus))) && (canonical is null ||
               string.Equals(item.Domain.Location, canonical, StringComparison.OrdinalIgnoreCase))).Take(2)];
        return new(matching.Length == 1 ? matching[0].Domain.Id : null, kind, id, matching.Length == 1 ? null : hint);
    }

    private static FileStream OpenDomain(WorkspaceGraphScope scope, WorkspaceStorageDomain domain) =>
        domain.Kind == WorkspaceStorageKind.ExecutionLedger && scope.Deployment is { } path
            ? OpenDeployment(path) : OpenPhysical(domain.Location);

    private static FileStream OpenDeployment(string path) =>
        Directory.Exists(WorkspaceStorageProbe.Canonical(Path.Combine(path, ".cmakeworkflow")))
            ? WorkspaceDeploymentLease.Open(path, exclusive: true)
            : throw new DirectoryNotFoundException("Adopted deployment metadata is absent.");

    private static FileStream OpenPhysical(string path)
    {
        _ = WorkspaceStorageProbe.Canonical(path);
        return Path.Exists(path) ? DeploymentStorageLease.Open(path, exclusive: true) :
            throw new FileNotFoundException("Registered graph namespace is absent.", path);
    }

    private sealed class InspectionLeases : IDisposable
    {
        private readonly List<FileStream> held = [];

        internal void Hold(WorkspaceCatalog catalog, WorkspaceGraphScope scope, CancellationToken ct)
        {
            if (scope.BindingsTruncated)
            {
                throw new InvalidOperationException("The Workspace exceeds the coordinated graph domain limit.");
            }
            if (scope.Deployment is { } deployment)
            {
                held.Add(OpenDeployment(deployment));
            }
            foreach (string path in scope.Bindings.Where(item => item.Domain.Kind != WorkspaceStorageKind.ExecutionLedger)
                .Select(item => item.Domain.Location).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                held.Add(OpenPhysical(path));
            }
            held.Add(OpenPhysical(catalog.DirectoryPath));
            held.Add(OpenPhysical(scope.EvidencePath));
        }

        public void Dispose()
        {
            for (int i = held.Count - 1; i >= 0; i--)
            {
                held[i].Dispose();
            }
        }
    }

    private sealed class Provider(string id, StorageDomainId domain, string schema, string boundary,
        Func<ResourceGraphWriter, CancellationToken, ValueTask> read) : IResourceReferenceProvider
    {
        public ReferenceProviderId Id { get; } = new(id);
        public StorageDomainId Domain => domain;
        public string Schema => schema;
        public string ConsistencyBoundary => boundary;
        public ValueTask EnumerateAsync(ResourceGraphWriter writer, CancellationToken cancellationToken) => read(writer, cancellationToken);
    }
}
