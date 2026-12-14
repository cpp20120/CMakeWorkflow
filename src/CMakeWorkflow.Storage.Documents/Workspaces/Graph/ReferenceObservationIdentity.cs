using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Envelope = Capnp.Generated.ReferenceObservation.ReferenceObservation;

namespace CMakeWorkflow.Storage.Documents.Workspaces.Graph;

/// <summary>Computes a versioned digest of coordinated metadata and authority inventories.</summary>
public static class ReferenceObservationIdentity
{
    internal static ResourceGraphResult Seal(ResourceGraphResult graph, CancellationToken ct)
    {
        GraphObservationGeneration generation = Compute(graph, ct);
        return graph with
        {
            Generation = generation,
            Roots = [.. graph.Roots.Select(root => root with { Generation = generation.Sha256 })]
        };
    }

    public static bool Verify(ResourceGraphResult graph, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return graph is { Consistency: GraphConsistency.Offline, Scope: not null, Generation: { } generation } &&
               graph.Roots.All(root => root.Generation == generation.Sha256) && generation == Compute(graph, ct);
    }

    private static GraphObservationGeneration Compute(ResourceGraphResult graph, CancellationToken ct)
    {
        GraphInspectionScope scope = graph.Scope!;
        ushort version = scope.RetentionAuthoritySha256 is not null || !graph.RetentionFacts.IsEmpty ||
                         graph.Roots.Any(static root => root.Root.NativeHold is not null)
            ? (ushort)2
            : (ushort)1;
        MessageBuilder message = new(MessageLimits.Default);
        Envelope.Builder frame = Envelope.InitRoot(message);
        frame.SetVersion(version);
        frame.SetScopeSha256(Hash("scope", w =>
        {
            w.Guid(scope.Catalog);
            w.Number((int)graph.Consistency);
            w.Number(graph.Complete ? 1 : 0);
            w.Number(scope.HasOpenSharedAuthority ? 1 : 0);
            w.Sequence(scope.Workspaces.OrderBy(static value => value.Id.Value), static (writer, value) =>
            {
                writer.Guid(value.Id.Value);
                writer.Guid(value.Tenant.Value);
                writer.Guid(value.Owner.Value);
                writer.Text(value.Name);
                writer.Number(value.Revision.Value);
            });
            w.Sequence(scope.Deployments.OrderBy(static value => value.Workspace.Value), static (writer, value) =>
            {
                writer.Guid(value.Workspace.Value);
                writer.Text(value.Location);
                writer.Text(value.NativeId);
            });
            w.Sequence(scope.Bindings.OrderBy(static value => value.Id.Value), static (writer, binding) =>
            {
                writer.Guid(binding.Id.Value);
                writer.Guid(binding.Workspace.Value);
                WorkspaceStorageDomain domain = binding.Domain;
                writer.Guid(domain.Id.Value);
                writer.Number((int)domain.Kind);
                writer.Text(domain.Location);
                writer.Text(domain.Schema);
                writer.Number((int)domain.Capabilities);
                writer.Guid(domain.Tenant.Value);
                writer.Guid(domain.Authority.Value);
                writer.Number((int)domain.Mode);
                writer.Text(domain.ShareContract);
            });
            w.Sequence(scope.RequiredDomains.OrderBy(static value => value.Value),
                static (writer, value) => writer.Guid(value.Value));
            w.Sequence(scope.BoundaryGaps.OrderBy(static value => value.Family, StringComparer.Ordinal)
                    .ThenBy(static value => value.Coverage)
                    .ThenBy(static value => value.Detail, StringComparer.Ordinal),
                WriteGap);
            if (version == 2)
            {
                w.Text(scope.RetentionAuthoritySha256);
                w.Sequence(graph.RetentionFacts, static (writer, fact) =>
                {
                    writer.Identity(fact.Resource);
                    writer.Number((int)fact.Family);
                    writer.Number(fact.CompletedUtc?.UtcTicks ?? 0);
                });
            }
        }, ct));
        frame.SetProvidersSha256(Hash("providers", w => w.Sequence(graph.Providers, static (writer, provider) =>
        {
            writer.Text(provider.Provider.Value);
            writer.Guid(provider.Domain.Value);
            writer.Text(provider.Schema);
            writer.Text(provider.Boundary);
            writer.Number((int)provider.Coverage);
            writer.Number(provider.ReferencesComplete ? 1 : 0);
            writer.Number(provider.RootsComplete ? 1 : 0);
            writer.Sequence(provider.SupportedResourceKinds, static (item, kind) => item.Number((int)kind));
            writer.Sequence(provider.CompleteResourceKinds, static (item, kind) => item.Number((int)kind));
            writer.Sequence(provider.ReferenceFamilies, static (item, family) => item.Text(family));
            writer.Sequence(provider.Gaps, WriteGap);
        }), ct));
        frame.SetResourcesSha256(Hash("resources",
            w => w.Sequence(graph.Resources, static (writer, value) => writer.Identity(value)), ct));
        frame.SetReferencesSha256(Hash("references", w => w.Sequence(graph.References, static (writer, value) =>
        {
            ResourceReference reference = value.Reference;
            writer.Text(value.Provider.Value);
            writer.Identity(reference.Source);
            writer.Target(reference.Target);
            writer.Text(reference.Family);
            writer.Number((int)reference.Semantics);
            writer.Number((int)reference.Existence);
            writer.Number((int)reference.Retention);
            writer.Number((int)value.Resolution);
        }), ct));
        frame.SetRootsSha256(Hash("roots", w => w.Sequence(graph.Roots, (writer, value) =>
        {
            RetentionRoot root = value.Root;
            writer.Target(root.Target);
            writer.Identity(root.Evidence);
            writer.Text(root.Authority.Value);
            writer.Number((int)root.Kind);
            writer.Number((int)root.Protection);
            writer.Text(root.Reason);
            writer.Text(root.Lifecycle);
            writer.Guid(root.Workspace?.Value ?? Guid.Empty);
            writer.Number((int)value.Resolution);
            if (version == 2)
            {
                writer.Number(root.NativeHold.HasValue ? 1 : 0);
                if (root.NativeHold is { } hold)
                {
                    writer.Identity(hold);
                }
            }
        }), ct));
        frame.SetOwnershipSha256(Hash("ownership", w => w.Sequence(graph.Ownership, static (writer, value) =>
        {
            writer.Identity(value.Resource);
            writer.Guid(value.Workspace.Value);
            writer.Number((int)value.Mode);
            writer.Text(value.Authority.Value);
        }), ct));
        frame.SetDiagnosticsSha256(Hash("diagnostics", w => w.Sequence(graph.Diagnostics, static (writer, value) =>
        {
            writer.Number((int)value.Problem);
            writer.Text(value.Detail);
            writer.Text(value.Provider?.Value);
            writer.Number(value.Resource.HasValue ? 1 : 0);
            if (value.Resource is { } resource)
            {
                writer.Identity(resource);
            }
        }), ct));
        return new(version, WorkspaceIdentity.Digest(CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()))));
    }

    private static void WriteGap(CanonicalHash writer, ReferenceGap gap)
    {
        writer.Text(gap.Family);
        writer.Number((int)gap.Coverage);
        writer.Text(gap.Detail);
    }

    private static string Hash(string section, Action<CanonicalHash> write, CancellationToken ct)
    {
        using CanonicalHash writer = new(ct);
        writer.Text("cmwf-reference-observation-v1");
        writer.Text(section);
        write(writer);
        return Convert.ToHexStringLower(writer.Finish());
    }

    internal sealed class CanonicalHash(CancellationToken ct) : IDisposable
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        internal void Sequence<T>(IEnumerable<T> values, Action<CanonicalHash, T> write)
        {
            foreach (T value in values)
            {
                ct.ThrowIfCancellationRequested();
                Number(1);
                write(this, value);
            }

            Number(0);
        }

        internal void Number(long value)
        {
            Span<byte> data = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(data, value);
            hash.AppendData(data);
        }

        internal void Guid(Guid value)
        {
            Span<byte> data = stackalloc byte[16];
            _ = value.TryWriteBytes(data, bigEndian: true, out _);
            hash.AppendData(data);
        }

        internal void Text(string? value)
        {
            if (value is null)
            {
                Number(-1);
                return;
            }

            int size = Utf8.GetByteCount(value);
            Number(size);
            byte[]? rented = null;
            Span<byte> data = size <= 512
                ? stackalloc byte[size]
                : (rented = ArrayPool<byte>.Shared.Rent(size)).AsSpan(0, size);
            try
            {
                _ = Utf8.GetBytes(value, data);
                hash.AppendData(data);
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        internal void Identity(ResourceIdentity value)
        {
            Guid(value.Domain.Value);
            Number((int)value.Kind);
            Text(value.NativeId);
        }

        internal void Target(ResourceTarget value)
        {
            Guid(value.Domain?.Value ?? System.Guid.Empty);
            Number((int)value.Kind);
            Text(value.NativeId);
            Text(value.AuthorityHint);
        }

        internal byte[] Finish() => hash.GetHashAndReset();
        public void Dispose() => hash.Dispose();
    }
}