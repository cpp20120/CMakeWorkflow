using System.Collections.Immutable;
using System.Security.Cryptography;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public readonly record struct WorkspaceId(Guid Value);

public readonly record struct TenantId(Guid Value);

public readonly record struct PrincipalId(Guid Value);

public readonly record struct StorageDomainId(Guid Value);

public readonly record struct StorageBindingId(Guid Value);

public readonly record struct WorkspaceRevision(long Value);

public sealed record WorkspaceDescriptor(
    WorkspaceId Id,
    TenantId Tenant,
    PrincipalId Owner,
    string Name,
    WorkspaceRevision Revision);

public enum WorkspaceStorageKind
{
    None,
    ExecutionLedger,
    DocumentStore,
    IndexedCas,
    Lore,
    ManagedTooling,
    EnvironmentState,
    History,
    Pipeline,
    Controller,
    Campaign
}

[Flags]
public enum WorkspaceStorageCapabilities
{
    None = 0,
    Execution = 1,
    Documents = 2,
    IndexedContent = 4,
    ActionCache = 8,
    Provenance = 16,
    Controller = 32,
    Corpus = 64
}

public enum WorkspaceStorageMode
{
    None,
    Dedicated,
    Shared
}

public sealed record WorkspaceStorageDomain(
    StorageDomainId Id,
    WorkspaceStorageKind Kind,
    string Location,
    string Schema,
    WorkspaceStorageCapabilities Capabilities,
    TenantId Tenant,
    PrincipalId Authority,
    WorkspaceStorageMode Mode,
    string? ShareContract);

public sealed record WorkspaceStorageBinding(StorageBindingId Id, WorkspaceId Workspace, WorkspaceStorageDomain Domain);

public enum WorkspaceMutationKind
{
    None,
    Create,
    Register,
    Adopt
}

public sealed record WorkspaceMutationReceipt(
    Guid Operation,
    WorkspaceId Workspace,
    WorkspaceRevision Revision,
    string IntentSha256,
    DocumentId DescriptorDocument,
    DocumentId? PlanDocument,
    WorkspaceMutationKind Kind);

public sealed record WorkspaceMutationResult(
    WorkspaceDescriptor Descriptor,
    WorkspaceMutationReceipt Receipt,
    DocumentId ReceiptDocument);

internal sealed record AdoptionBinding(
    StorageBindingId Id,
    StorageDomainId Domain,
    WorkspaceStorageKind Kind,
    string Location,
    string Schema,
    WorkspaceStorageCapabilities Capabilities);

internal sealed record WorkspaceAdoptionPlan(
    Guid Operation,
    WorkspaceId Workspace,
    WorkspaceRevision ExpectedRevision,
    Guid Catalog,
    string Deployment,
    string LegacyId,
    ushort Epoch,
    string Fingerprint,
    ImmutableArray<AdoptionBinding> Bindings);

internal static class WorkspaceIdentity
{
    internal static string Encode(Guid value) => value != Guid.Empty
        ? value.ToString("D")
        : throw new ArgumentException("Identity must be a nonempty UUID.");

    internal static Guid Parse(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty
        ? id
        : throw new InvalidDataException("Expected a nonempty UUID.");

    internal static long Revision(long value) =>
        value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));

    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static string RequireText(string? value, int maxLength = 4096) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl)
            ? value
            : throw new InvalidDataException("Workspace text is empty, oversized, or contains control characters.");

    internal static string RequireDigest(string? value) =>
        value is { Length: 64 } && value.All(static c => char.IsAsciiHexDigitLower(c))
            ? value
            : throw new InvalidDataException("Expected a lowercase SHA-256 digest.");
}