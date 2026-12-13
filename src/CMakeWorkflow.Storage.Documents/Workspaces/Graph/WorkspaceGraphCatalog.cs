using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

internal sealed record WorkspaceGraphScope(
    Guid Catalog,
    WorkspaceDescriptor Workspace,
    string? Deployment,
    string? LegacyId,
    string EvidencePath,
    ImmutableArray<WorkspaceStorageBinding> Bindings,
    bool BindingsTruncated)
{
    internal ImmutableArray<WorkspaceGraphScope> Peers { get; init; } = [];
    internal StorageDomainId CatalogDomain => Subdomain("catalog");
    internal StorageDomainId EvidenceDomain => Subdomain("evidence");

    internal ResourceIdentity Root =>
        new(CatalogDomain, ResourceKind.Workspace, WorkspaceIdentity.Encode(Workspace.Id.Value));

    private StorageDomainId Subdomain(string role)
    {
        byte[] bytes =
            SHA256.HashData(Encoding.ASCII.GetBytes("cmwf-workspace-domain-v1/" + WorkspaceIdentity.Encode(Catalog) +
                                                    "/" + role));
        bytes[6] = (byte)((bytes[6] & 15) | 128);
        bytes[8] = (byte)((bytes[8] & 63) | 128);
        return new(new Guid(bytes.AsSpan(0, 16), bigEndian: true));
    }
}

public sealed partial class WorkspaceCatalog
{
    internal WorkspaceGraphScope ReadGraphScope(WorkspaceId id) => ReadGraphSelection([id]).Workspaces[0];

    internal (ImmutableArray<WorkspaceGraphScope> Workspaces, ImmutableArray<ReferenceGap> Gaps) ReadGraphSelection(
        ImmutableArray<WorkspaceId> ids)
    {
        using SqliteConnection connection = Open(readOnly: true);
        using SqliteTransaction tx = BeginRead(connection);
        Guid catalog = ReadCatalogIdentity(connection, tx);
        ImmutableArray<WorkspaceGraphScope> scopes = [.. ids.Select(id => ReadGraphScope(connection, tx, catalog, id))];
        HashSet<WorkspaceId> selected = [.. ids];
        ImmutableArray<ReferenceGap>.Builder gaps = ImmutableArray.CreateBuilder<ReferenceGap>();
        foreach (WorkspaceStorageDomain domain in scopes.SelectMany(static value => value.Bindings)
                     .Select(static value => value.Domain)
                     .Where(static value => value.Mode == WorkspaceStorageMode.Shared)
                     .DistinctBy(static value => value.Id))
        {
            using SqliteCommand command = Command(connection, tx,
                static sql =>
                    sql.CommandText = "SELECT workspace FROM bindings WHERE domain=$id ORDER BY workspace LIMIT 129;",
                ("$id", WorkspaceIdentity.Encode(domain.Id.Value)));
            using SqliteDataReader row = command.ExecuteReader();
            while (row.Read())
            {
                if (!selected.Contains(new(WorkspaceIdentity.Parse(row.GetString(0)))))
                {
                    gaps.Add(new("shared-bindings", ReferenceCoverage.Partial,
                        "Another Workspace binding was excluded for domain " +
                        WorkspaceIdentity.Encode(domain.Id.Value)));
                    break;
                }
            }
        }

        return (scopes, gaps.ToImmutable());
    }

    private WorkspaceGraphScope ReadGraphScope(SqliteConnection connection, SqliteTransaction tx, Guid catalog,
        WorkspaceId id)
    {
        using SqliteCommand command = Command(connection, tx,
            static sql => sql.CommandText = "SELECT location,legacy_id FROM deployments WHERE workspace=$workspace;",
            ("$workspace", WorkspaceIdentity.Encode(id.Value)));
        string? deployment = null;
        string? legacy = null;
        using (SqliteDataReader row = command.ExecuteReader())
        {
            if (row.Read())
            {
                deployment = row.GetString(0);
                legacy = row.GetString(1);
            }
        }

        ImmutableArray<WorkspaceStorageBinding> bindings = ReadBindings(connection, tx, id, limit: 511);
        return new(catalog, ReadWorkspace(connection, tx, id), deployment, legacy, evidence,
            bindings.Length > 510 ? bindings[..510] : bindings, bindings.Length > 510);
    }

    internal void ReadGraphReferences(WorkspaceGraphScope scope, ResourceGraphWriter writer)
    {
        using SqliteConnection connection = Open(readOnly: true);
        using SqliteTransaction tx = BeginRead(connection);
        if (ReadCatalogIdentity(connection, tx) != scope.Catalog ||
            ReadWorkspace(connection, tx, scope.Workspace.Id) != scope.Workspace)
        {
            throw new InvalidOperationException("Workspace catalog changed during inspection.");
        }

        if (scope.BindingsTruncated)
        {
            writer.ReportGap("storage-bindings", ReferenceCoverage.Limited,
                "The Workspace exceeds the graph domain limit.");
        }

        ReferenceProviderId authority = new("workspace.catalog");
        ResourceIdentity root = scope.Root;
        writer.DescribeResourceKind(ResourceKind.Workspace);
        writer.DescribeResourceKind(ResourceKind.WorkspaceMutation);
        writer.DescribeReferenceFamily("workspace-storage-binding");
        writer.DescribeReferenceFamily("workspace-mutation");
        writer.DescribeReferenceFamily("workspace-descriptor");
        writer.DescribeReferenceFamily("workspace-receipt");
        writer.DescribeReferenceFamily("workspace-adoption-plan");
        writer.AddResource(root);
        writer.AddOwnership(new(root, scope.Workspace.Id, ResourceOwnershipMode.Exclusive, authority));
        foreach (WorkspaceStorageBinding binding in scope.Bindings)
        {
            writer.AddReference(GraphReferences.Observe(root, GraphReferences.DomainRoot(binding.Domain.Id),
                "workspace-storage-binding",
                TargetExistence.Required));
        }

        using SqliteCommand command = Command(connection, tx,
            static sql => sql.CommandText = ReceiptQuery + " WHERE workspace=$workspace ORDER BY revision;",
            ("$workspace", WorkspaceIdentity.Encode(scope.Workspace.Id.Value)));
        using SqliteDataReader row = command.ExecuteReader();
        while (row.Read())
        {
            ReceiptRow receipt = ReadReceipt(row);
            ResourceIdentity mutation = new(root.Domain, ResourceKind.WorkspaceMutation,
                WorkspaceIdentity.Encode(receipt.Receipt.Operation));
            writer.AddResource(mutation);
            writer.AddOwnership(new(mutation, scope.Workspace.Id, ResourceOwnershipMode.Exclusive, authority));
            GraphReferences.Root(writer, mutation, RetentionRootKind.WorkspaceEvidence,
                RetentionProtection.Authoritative,
                "Committed Workspace mutation and its immutable receipts", "committed", scope.Workspace.Id);
            writer.AddReference(new(root, ResourceTarget.From(mutation), "workspace-mutation",
                ReferenceSemantics.Ownership,
                TargetExistence.Required, TargetRetention.Retained));
            AddDocument(mutation, receipt.Receipt.DescriptorDocument, "workspace-descriptor");
            AddDocument(mutation, receipt.Document, "workspace-receipt");
            if (receipt.Receipt.PlanDocument is { } plan)
            {
                AddDocument(mutation, plan, "workspace-adoption-plan");
            }
        }

        void AddDocument(ResourceIdentity source, DocumentId id, string family) => writer.AddReference(
            GraphReferences.Retain(source, new ResourceIdentity(scope.EvidenceDomain, ResourceKind.Document, id.Value),
                family));
    }
}

internal static class GraphReferences
{
    internal static ResourceIdentity DomainRoot(StorageDomainId domain) =>
        new(domain, ResourceKind.StorageDomain, WorkspaceIdentity.Encode(domain.Value));

    internal static ResourceReference Observe(ResourceIdentity source, ResourceIdentity target, string family,
        TargetExistence existence = TargetExistence.Optional) =>
        new(source, ResourceTarget.From(target), family, ReferenceSemantics.NonRetaining, existence,
            TargetRetention.Unretained);

    internal static ResourceReference Retain(ResourceIdentity source, ResourceIdentity target, string family) =>
        new(source, ResourceTarget.From(target), family, ReferenceSemantics.StrongRetaining, TargetExistence.Required,
            TargetRetention.Retained);

    internal static void Root(ResourceGraphWriter writer, ResourceIdentity evidence, RetentionRootKind kind,
        RetentionProtection protection, string reason, string lifecycle, WorkspaceId? workspace = null,
        ResourceTarget? target = null) =>
        writer.DeclareRoot(new(target ?? ResourceTarget.From(evidence), evidence, writer.Authority, kind, protection,
            reason, lifecycle, workspace));

    internal static void Inventory(ResourceGraphWriter writer, ResourceIdentity resource)
    {
        writer.AddResource(resource);
        writer.AddReference(
            Observe(DomainRoot(resource.Domain), resource, "domain-inventory", TargetExistence.Required));
    }
}