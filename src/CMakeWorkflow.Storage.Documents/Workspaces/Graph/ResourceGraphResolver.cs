using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces.Graph;

/// <summary>Read-only federation over bounded provider observations. Completeness requires a coordinated offline boundary.</summary>
public static class ResourceGraphResolver
{
    private static readonly IComparer<ResourceIdentity> IdentityOrder = Comparer<ResourceIdentity>.Create(static (left, right) =>
    {
        int compared = left.Domain.Value.CompareTo(right.Domain.Value);
        if (compared == 0)
        {
            compared = left.Kind.CompareTo(right.Kind);
        }
        return compared == 0 ? string.CompareOrdinal(left.NativeId, right.NativeId) : compared;
    });

    public static async Task<ResourceGraphResult> InspectAsync(ResourceIdentity root, IEnumerable<IResourceReferenceProvider> providers,
        GraphConsistency consistency, ResourceGraphOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ct.ThrowIfCancellationRequested();
        _ = WorkspaceIdentity.Encode(root.Domain.Value);
        RequireIdentity(root.Kind, root.NativeId);
        options ??= new();
        if (options.MaxResources is < 1 or > 250_000 || options.MaxReferences is < 1 or > 1_000_000 ||
            options.MaxReadBytes is < 1 or > 4L * 1024 * 1024 * 1024 ||
            consistency is not (GraphConsistency.Offline or GraphConsistency.BestEffort))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid inspection mode or resource budget.");
        }
        GraphObservations observations = new(options);
        Dictionary<StorageDomainId, ReferenceProviderCoverage> coverage = [];
        foreach (IResourceReferenceProvider provider in providers.Take(513).OrderBy(item => item.Domain != root.Domain).ThenBy(static item => item.Domain.Value))
        {
            ct.ThrowIfCancellationRequested();
            _ = WorkspaceIdentity.Encode(provider.Domain.Value);
            _ = WorkspaceIdentity.RequireText(provider.Id.Value, 128);
            if (coverage.Count == 512 || coverage.ContainsKey(provider.Domain))
            {
                throw new ArgumentException("Inspection requires at most one provider per domain and at most 512 domains.", nameof(providers));
            }
            ResourceGraphWriter writer = new(observations, provider, ct);
            try
            {
                await provider.EnumerateAsync(writer, ct).ConfigureAwait(false);
            }
            catch (GraphLimitException error)
            {
                writer.ReportGap("budget", ReferenceCoverage.Limited, error.Message);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException
                or NotSupportedException or InvalidOperationException or FormatException or ArgumentException or BadImageFormatException
                or DllNotFoundException or EntryPointNotFoundException)
            {
                string message = error.Message.ReplaceLineEndings(" ");
                writer.ReportGap("enumeration", error is NotSupportedException ? ReferenceCoverage.Unsupported : ReferenceCoverage.Unavailable,
                    string.IsNullOrWhiteSpace(message) ? "Provider failed." : message[..Math.Min(message.Length, 1024)]);
            }
            coverage.Add(provider.Domain, writer.Coverage());
        }

        return Traverse(root, observations, coverage, consistency, ct);
    }

    internal static void RequireIdentity(ResourceKind kind, string id)
    {
        if (kind == ResourceKind.None || !Enum.IsDefined(kind))
        {
            throw new InvalidDataException("Unknown resource identity kind.");
        }
        _ = WorkspaceIdentity.RequireText(id, 4096);
    }

    private static ResourceGraphResult Traverse(ResourceIdentity root, GraphObservations graph,
        Dictionary<StorageDomainId, ReferenceProviderCoverage> coverage, GraphConsistency consistency, CancellationToken ct)
    {
        List<GraphDiagnostic> diagnostics = [];
        foreach (ReferenceProviderCoverage provider in coverage.Values)
        {
            foreach (ReferenceGap gap in provider.Gaps)
            {
                diagnostics.Add(new(gap.Coverage == ReferenceCoverage.Limited ? GraphProblem.Limit : GraphProblem.IncompleteProvider,
                    gap.Family + ": " + gap.Detail, provider.Provider));
            }
        }

        if (consistency != GraphConsistency.Offline)
        {
            diagnostics.Add(new(GraphProblem.Unverified, "Provider observations were not coordinated under an offline boundary."));
        }

        Queue<ResourceIdentity> work = new();
        HashSet<ResourceIdentity> seen = [];
        List<InspectedReference> references = [];
        if (graph.Nodes.Contains(root))
        {
            _ = seen.Add(root);
            work.Enqueue(root);
        }
        else
        {
            TargetResolution status = Resolve(ResourceTarget.From(root), TargetExistence.Required, graph, coverage);
            diagnostics.Add(new(status == TargetResolution.MissingRequired ? GraphProblem.MissingRequired : GraphProblem.Unverified,
                "The inspection root was not enumerated.", Resource: root));
        }

        while (work.TryDequeue(out ResourceIdentity source))
        {
            ct.ThrowIfCancellationRequested();
            if (!graph.Edges.TryGetValue(source, out List<ResourceReference>? edges))
            {
                continue;
            }

            ReferenceProviderId provider = coverage[source.Domain].Provider;
            foreach (ResourceReference reference in edges.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                TargetResolution status = Resolve(reference.Target, reference.Existence, graph, coverage);
                references.Add(new(provider, reference, status));
                AddDiagnostics(diagnostics, reference, status, provider);
                if (status == TargetResolution.Resolved && reference.Target.Domain is { } domain)
                {
                    ResourceIdentity target = new(domain, reference.Target.Kind, reference.Target.NativeId);
                    if (seen.Add(target) && !graph.Options.DirectReferences)
                    {
                        work.Enqueue(target);
                    }
                }
            }
        }

        ImmutableArray<ResourceOwnership> ownership = [.. graph.Ownership.Where(claim => seen.Contains(claim.Resource))
            .Distinct().OrderBy(claim => claim.Resource, IdentityOrder).ThenBy(claim => claim.Workspace.Value)];
        foreach (IGrouping<ResourceIdentity, ResourceOwnership> claims in ownership.GroupBy(static claim => claim.Resource))
        {
            if (claims.Any(static claim => claim.Mode == ResourceOwnershipMode.Exclusive) && claims.Count() > 1)
            {
                diagnostics.Add(new(GraphProblem.OwnershipConflict, "Conflicting ownership declarations.", Resource: claims.Key));
            }
        }

        return new(consistency, diagnostics.Count == 0, [.. seen.Order(IdentityOrder)],
            [.. references.OrderBy(item => item.Reference.Source, IdentityOrder)
                .ThenBy(item => item.Reference.Family, StringComparer.Ordinal).ThenBy(item => item.Reference.Target.Domain?.Value)
                .ThenBy(item => item.Reference.Target.Kind).ThenBy(item => item.Reference.Target.NativeId, StringComparer.Ordinal)
                .ThenBy(item => item.Reference.Target.AuthorityHint, StringComparer.Ordinal).ThenBy(item => item.Reference.Semantics)
                .ThenBy(item => item.Reference.Existence).ThenBy(item => item.Reference.Retention)], ownership,
            [.. coverage.Values.OrderBy(static item => item.Domain.Value)],
            [.. diagnostics.OrderBy(static item => item.Problem).ThenBy(static item => item.Provider?.Value, StringComparer.Ordinal)
                .ThenBy(static item => item.Resource.GetValueOrDefault(), IdentityOrder).ThenBy(static item => item.Detail, StringComparer.Ordinal)]);
    }

    private static TargetResolution Resolve(ResourceTarget target, TargetExistence existence, GraphObservations graph,
        Dictionary<StorageDomainId, ReferenceProviderCoverage> coverage)
    {
        return target.Domain is not { } domain ? TargetResolution.External :
            graph.Nodes.Contains(new(domain, target.Kind, target.NativeId)) ? TargetResolution.Resolved :
            coverage.TryGetValue(domain, out ReferenceProviderCoverage? provider) && provider.CompleteResourceKinds.Contains(target.Kind)
                ? existence == TargetExistence.Required ? TargetResolution.MissingRequired : TargetResolution.MissingOptional
                : TargetResolution.Unverified;
    }

    private static void AddDiagnostics(List<GraphDiagnostic> diagnostics, ResourceReference reference, TargetResolution status,
        ReferenceProviderId provider)
    {
        if (reference.Semantics == ReferenceSemantics.Unknown || !Enum.IsDefined(reference.Semantics) ||
            reference.Existence == TargetExistence.Unknown || !Enum.IsDefined(reference.Existence) ||
            reference.Retention == TargetRetention.Unknown || !Enum.IsDefined(reference.Retention) ||
            (reference.Semantics == ReferenceSemantics.StrongRetaining && reference.Retention != TargetRetention.Retained) ||
            (reference.Semantics is ReferenceSemantics.NonRetaining or ReferenceSemantics.DerivedIndex &&
                reference.Retention != TargetRetention.Unretained))
        {
            diagnostics.Add(new(GraphProblem.UnknownSemantics, reference.Family, provider, reference.Source));
        }

        GraphProblem issue = status switch
        {
            TargetResolution.MissingRequired => GraphProblem.MissingRequired,
            TargetResolution.External => GraphProblem.UnresolvedExternal,
            TargetResolution.Unverified => GraphProblem.Unverified,
            TargetResolution.None or TargetResolution.Resolved or TargetResolution.MissingOptional => GraphProblem.None,
            _ => GraphProblem.Unverified
        };
        if (issue != GraphProblem.None)
        {
            diagnostics.Add(new(issue, reference.Family + " -> " + reference.Target.NativeId, provider, reference.Source));
        }
    }
}
