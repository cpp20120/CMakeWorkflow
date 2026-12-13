using System.Diagnostics;

namespace CMakeWorkflow.Storage.Documents.Workspaces.Graph;

/// <summary>A bounded observation sink for one provider. Only that provider may describe resources in its domain.</summary>
public sealed class ResourceGraphWriter
{
    private readonly GraphObservations observations;
    private readonly IResourceReferenceProvider provider;
    private readonly CancellationToken cancellationToken;
    private readonly List<ReferenceGap> gaps = [];
    private readonly HashSet<ResourceKind> completeKinds = [];
    private readonly HashSet<ResourceKind> supportedKinds = [];
    private readonly HashSet<string> referenceFamilies = new(StringComparer.Ordinal);
    private ReferenceCoverage worstGap;
    private bool referencesComplete;
    private bool rootsComplete;

    internal ResourceGraphWriter(GraphObservations observations, IResourceReferenceProvider provider,
        CancellationToken cancellationToken)
    {
        this.observations = observations;
        this.provider = provider;
        this.cancellationToken = cancellationToken;
    }

    public ReferenceProviderId Authority => provider.Id;
    public bool IsInventory => observations.IsInventory;
    public bool HasRetentionAuthority => observations.HasRetentionAuthority;

    public void AddResource(ResourceIdentity resource)
    {
        RequireSource(resource);
        if (!observations.Nodes.Contains(resource) && observations.Nodes.Count == observations.Options.MaxResources)
        {
            throw new GraphLimitException("Resource enumeration limit reached.");
        }

        _ = observations.Nodes.Add(resource);
        _ = supportedKinds.Add(resource.Kind);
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

        DescribeReferenceFamily(reference.Family);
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
        if (ownership.Authority != provider.Id ||
            ownership.Mode is not (ResourceOwnershipMode.Exclusive or ResourceOwnershipMode.Shared) ||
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

    public void DescribeResourceKind(ResourceKind kind)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (kind == ResourceKind.None || !Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        _ = supportedKinds.Add(kind);
    }

    public void DescribeReferenceFamily(string family)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = WorkspaceIdentity.RequireText(family, 128);
        if (!referenceFamilies.Contains(family) && referenceFamilies.Count >= 256)
        {
            throw new GraphLimitException("Reference family limit reached.");
        }

        _ = referenceFamilies.Add(family);
    }

    /// <summary>Certifies the provider's declared enumeration boundary after all applicable families were inspected.</summary>
    public void CompleteReferences() => referencesComplete = worstGap == ReferenceCoverage.Unknown;

    /// <summary>Certifies that all applicable root families in this authority scope were inspected.</summary>
    public void CompleteRoots() => rootsComplete = worstGap == ReferenceCoverage.Unknown;

    public void DeclareRoot(RetentionRoot root)
    {
        long started = Stopwatch.GetTimestamp();
        ArgumentNullException.ThrowIfNull(root);
        RequireSource(root.Evidence);
        ResourceGraphResolver.RequireIdentity(root.Target.Kind, root.Target.NativeId);
        if (root.Target.Domain is { Value: var domain } && domain == Guid.Empty)
        {
            throw new InvalidDataException("A bound retention target requires a valid domain.");
        }

        if (root.Target.AuthorityHint is { } hint)
        {
            _ = WorkspaceIdentity.RequireText(hint, 1024);
        }

        if (root.Authority != provider.Id || !observations.Nodes.Contains(root.Evidence) ||
            root.Kind == RetentionRootKind.None || !Enum.IsDefined(root.Kind) || !Enum.IsDefined(root.Protection))
        {
            throw new InvalidDataException("Invalid retention root authority or evidence.");
        }

        if (root.Workspace is { Value: var workspace } && workspace == Guid.Empty)
        {
            throw new InvalidDataException("A scoped retention root requires a valid Workspace.");
        }

        if (root.NativeHold is { } hold)
        {
            ResourceGraphResolver.RequireIdentity(hold.Kind, hold.NativeId);
            if (hold.Domain != root.Target.Domain || hold.Kind != ResourceKind.DocumentRetention ||
                root.Target.Kind != ResourceKind.Document)
            {
                throw new InvalidDataException("A native hold must bind a document in its own Document Store.");
            }
        }

        _ = WorkspaceIdentity.RequireText(root.Reason, 256);
        _ = WorkspaceIdentity.RequireText(root.Lifecycle, 128);
        if (observations.Roots.Count >= observations.Options.MaxReferences)
        {
            throw new GraphLimitException("Retention root limit reached.");
        }

        observations.Roots.Add(root);
        observations.RootCollection += Stopwatch.GetElapsedTime(started);
    }

    public void AddRetentionFact(ResourceRetentionFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        RequireSource(fact.Resource);
        if (!observations.Nodes.Contains(fact.Resource) || fact.Family == RetentionFamily.None ||
            !Enum.IsDefined(fact.Family) ||
            (!observations.Facts.TryAdd(fact.Resource, fact) && observations.Facts[fact.Resource] != fact))
        {
            throw new InvalidDataException("Invalid or conflicting native retention lifecycle evidence.");
        }
    }

    public void CompleteKind(ResourceKind kind)
    {
        DescribeResourceKind(kind);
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

    internal void Fail(string family, ReferenceCoverage coverage, string detail)
    {
        completeKinds.Clear();
        referencesComplete = false;
        rootsComplete = false;
        ReportGap(family, coverage, detail);
    }

    internal ReferenceProviderCoverage Coverage(bool inventory) => new(provider.Id, provider.Domain, provider.Schema,
        provider.ConsistencyBoundary,
        gaps.Count == 0
            ? referencesComplete && (!inventory || (rootsComplete && supportedKinds.IsSubsetOf(completeKinds)))
                ? ReferenceCoverage.Complete
                : ReferenceCoverage.Partial
            : worstGap,
        [.. completeKinds.Order()], [
            .. gaps.OrderBy(static gap => gap.Family, StringComparer.Ordinal).ThenBy(static gap => gap.Coverage)
                .ThenBy(static gap => gap.Detail, StringComparer.Ordinal)
        ])
    {
        SupportedResourceKinds = [.. supportedKinds.Order()],
        ReferenceFamilies = [.. referenceFamilies.Order(StringComparer.Ordinal)],
        ReferencesComplete = referencesComplete,
        RootsComplete = rootsComplete
    };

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

internal sealed class GraphObservations(ResourceGraphOptions options, bool inventory, bool hasRetentionAuthority)
{
    internal ResourceGraphOptions Options { get; } = options;
    internal bool IsInventory { get; } = inventory;
    internal bool HasRetentionAuthority { get; } = hasRetentionAuthority;
    internal HashSet<ResourceIdentity> Nodes { get; } = [];
    internal Dictionary<ResourceIdentity, List<ResourceReference>> Edges { get; } = [];
    internal List<ResourceOwnership> Ownership { get; } = [];
    internal List<RetentionRoot> Roots { get; } = [];
    internal Dictionary<ResourceIdentity, ResourceRetentionFact> Facts { get; } = [];
    internal TimeSpan RootCollection { get; set; }
    internal int ReferenceCount { get; set; }
    internal long BytesRead { get; set; }
}

/// <summary>Stops a provider when an inspection budget is exhausted.</summary>
public sealed class GraphLimitException : Exception
{
    public GraphLimitException()
    {
    }

    public GraphLimitException(string message) : base(message)
    {
    }

    public GraphLimitException(string message, Exception innerException) : base(message, innerException)
    {
    }
}