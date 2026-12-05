namespace CMakeWorkflow.Storage.Documents.Workspaces.Graph;

/// <summary>A bounded observation sink for one provider. Only that provider may describe resources in its domain.</summary>
public sealed class ResourceGraphWriter
{
    private readonly GraphObservations observations;
    private readonly IResourceReferenceProvider provider;
    private readonly CancellationToken cancellationToken;
    private readonly List<ReferenceGap> gaps = [];
    private readonly HashSet<ResourceKind> completeKinds = [];
    private ReferenceCoverage worstGap;

    internal ResourceGraphWriter(GraphObservations observations, IResourceReferenceProvider provider, CancellationToken cancellationToken)
    {
        this.observations = observations;
        this.provider = provider;
        this.cancellationToken = cancellationToken;
    }

    public void AddResource(ResourceIdentity resource)
    {
        RequireSource(resource);
        if (!observations.Nodes.Contains(resource) && observations.Nodes.Count == observations.Options.MaxResources)
        {
            throw new GraphLimitException("Resource enumeration limit reached.");
        }
        _ = observations.Nodes.Add(resource);
    }

    public void AddReference(ResourceReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        RequireSource(reference.Source);
        ResourceGraphResolver.RequireIdentity(reference.Target.Kind, reference.Target.NativeId);
        if (reference.Target.Domain is { Value: var domain } && domain == Guid.Empty)
        {
            throw new InvalidDataException("A bound reference target requires a valid domain.");
        }
        _ = WorkspaceIdentity.RequireText(reference.Family, 128);
        if (reference.Target.AuthorityHint is { } hint)
        {
            _ = WorkspaceIdentity.RequireText(hint, 1024);
        }
        if (!observations.Nodes.Contains(reference.Source))
        {
            throw new InvalidDataException("Provider emitted an outgoing reference before its source.");
        }
        if (observations.ReferenceCount == observations.Options.MaxReferences)
        {
            throw new GraphLimitException("Reference enumeration limit reached.");
        }
        if (!observations.Edges.TryGetValue(reference.Source, out List<ResourceReference>? edges))
        {
            edges = [];
            observations.Edges.Add(reference.Source, edges);
        }
        edges.Add(reference);
        observations.ReferenceCount++;
    }

    public void AddOwnership(ResourceOwnership ownership)
    {
        ArgumentNullException.ThrowIfNull(ownership);
        RequireSource(ownership.Resource);
        _ = WorkspaceIdentity.Encode(ownership.Workspace.Value);
        if (ownership.Authority != provider.Id || ownership.Mode is not (ResourceOwnershipMode.Exclusive or ResourceOwnershipMode.Shared) ||
            !observations.Nodes.Contains(ownership.Resource))
        {
            throw new InvalidDataException("Invalid resource ownership declaration.");
        }
        if (observations.Ownership.Count == observations.Options.MaxReferences)
        {
            throw new GraphLimitException("Ownership enumeration limit reached.");
        }
        observations.Ownership.Add(ownership);
    }

    public void ConsumeBytes(long bytes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (bytes > observations.Options.MaxReadBytes - observations.BytesRead)
        {
            throw new GraphLimitException("Payload read budget reached.");
        }
        observations.BytesRead += bytes;
    }

    public void CompleteKind(ResourceKind kind)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (kind == ResourceKind.None || !Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }
        _ = completeKinds.Add(kind);
    }

    public void ReportGap(string family, ReferenceCoverage coverage, string detail)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (coverage == ReferenceCoverage.Complete || !Enum.IsDefined(coverage))
        {
            throw new ArgumentOutOfRangeException(nameof(coverage));
        }
        _ = WorkspaceIdentity.RequireText(family, 128);
        _ = WorkspaceIdentity.RequireText(detail, 4096);
        worstGap = (ReferenceCoverage)Math.Max((int)worstGap, (int)coverage);
        ReferenceGap gap = new(family, coverage, detail);
        if (gaps.Count < 32 && !gaps.Contains(gap))
        {
            gaps.Add(gap);
        }
    }

    internal ReferenceProviderCoverage Coverage() => new(provider.Id, provider.Domain, provider.Schema, provider.ConsistencyBoundary,
        gaps.Count == 0 ? ReferenceCoverage.Complete : worstGap,
        [.. completeKinds.Order()], [.. gaps.OrderBy(static gap => gap.Family, StringComparer.Ordinal).ThenBy(static gap => gap.Detail, StringComparer.Ordinal)]);

    private void RequireSource(ResourceIdentity resource)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (resource.Domain != provider.Domain)
        {
            throw new InvalidDataException("Provider emitted a resource in a different authority domain.");
        }
        ResourceGraphResolver.RequireIdentity(resource.Kind, resource.NativeId);
    }
}

internal sealed class GraphObservations(ResourceGraphOptions options)
{
    internal ResourceGraphOptions Options { get; } = options;
    internal HashSet<ResourceIdentity> Nodes { get; } = [];
    internal Dictionary<ResourceIdentity, List<ResourceReference>> Edges { get; } = [];
    internal List<ResourceOwnership> Ownership { get; } = [];
    internal int ReferenceCount { get; set; }
    internal long BytesRead { get; set; }
}

/// <summary>Stops a provider when an inspection budget is exhausted.</summary>
public sealed class GraphLimitException : Exception
{
    public GraphLimitException() { }
    public GraphLimitException(string message) : base(message) { }
    public GraphLimitException(string message, Exception innerException) : base(message, innerException) { }
}
