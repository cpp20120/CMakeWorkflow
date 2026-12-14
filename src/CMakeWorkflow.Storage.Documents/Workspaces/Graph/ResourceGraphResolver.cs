using System.Diagnostics;
using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces.Graph;

/// <summary>Read-only federation over bounded provider observations. Completeness requires a coordinated offline boundary.</summary>
public static class ResourceGraphResolver
{
    internal static readonly IComparer<ResourceIdentity> IdentityOrder =
        Comparer<ResourceIdentity>.Create(static (left, right) =>
        {
            int compared = left.Domain.Value.CompareTo(right.Domain.Value);
            if (compared == 0)
            {
                compared = left.Kind.CompareTo(right.Kind);
            }

            return compared == 0 ? string.CompareOrdinal(left.NativeId, right.NativeId) : compared;
        });

    public static Task<ResourceGraphResult> InspectAsync(ResourceIdentity root,
        IEnumerable<IResourceReferenceProvider> providers,
        GraphConsistency consistency, ResourceGraphOptions? options = null, CancellationToken ct = default) =>
        ReadAsync(root, null, providers, consistency, options, ct);

    /// <summary>Observes the full inventory of the selected authorities. The caller must hold the declared offline boundary.</summary>
    public static Task<ResourceGraphResult> ObserveAsync(GraphInspectionScope scope,
        IEnumerable<IResourceReferenceProvider> providers,
        GraphConsistency consistency, ResourceGraphOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.Catalog == Guid.Empty || scope.Workspaces.IsDefaultOrEmpty || scope.Workspaces.Length > 128 ||
               scope.RequiredDomains.IsDefaultOrEmpty || scope.RequiredDomains.Length > 512 ||
               scope.Bindings.IsDefault || scope.Deployments.IsDefault || scope.BoundaryGaps.IsDefault
            ? throw new ArgumentException("Invalid graph authority scope.", nameof(scope))
            : ReadAsync(null, scope, providers, consistency, options, ct);
    }

    private static async Task<ResourceGraphResult> ReadAsync(ResourceIdentity? root, GraphInspectionScope? scope,
        IEnumerable<IResourceReferenceProvider> providers, GraphConsistency consistency, ResourceGraphOptions? options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ct.ThrowIfCancellationRequested();
        if (root is { } start)
        {
            _ = WorkspaceIdentity.Encode(start.Domain.Value);
            RequireIdentity(start.Kind, start.NativeId);
        }

        options ??= new();
        if (options.MaxResources is < 1 or > 250_000 || options.MaxReferences is < 1 or > 1_000_000 ||
            options.MaxReadBytes is < 1 or > 4L * 1024 * 1024 * 1024 ||
            consistency is not (GraphConsistency.Offline or GraphConsistency.BestEffort))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid inspection mode or resource budget.");
        }

        if (scope is not null && options.DirectReferences)
        {
            throw new ArgumentException("An inventory observation requires full outgoing references.", nameof(options));
        }

        GraphObservations observations = new(options, scope is not null, scope?.RetentionAuthoritySha256 is not null);
        long started = Stopwatch.GetTimestamp();
        Dictionary<StorageDomainId, ReferenceProviderCoverage> coverage = [];
        foreach (IResourceReferenceProvider provider in providers.Take(513).OrderBy(item => item.Domain != root?.Domain)
                     .ThenBy(static item => item.Domain.Value))
        {
            ct.ThrowIfCancellationRequested();
            _ = WorkspaceIdentity.Encode(provider.Domain.Value);
            _ = WorkspaceIdentity.RequireText(provider.Id.Value, 128);
            if (coverage.Count == 512 || coverage.ContainsKey(provider.Domain))
            {
                throw new ArgumentException(
                    "Inspection requires at most one provider per domain and at most 512 domains.", nameof(providers));
            }

            ResourceGraphWriter writer = new(observations, provider, ct);
            WorkspaceStorageBinding? binding =
                scope?.Bindings.FirstOrDefault(entry => entry.Domain.Id == provider.Domain);
            try
            {
                if (scope is not null && (!scope.RequiredDomains.Contains(provider.Domain) ||
                                          (binding is not null && binding.Domain.Schema != provider.Schema)))
                {
                    throw new NotSupportedException("Provider domain or schema is outside the coordinated scope.");
                }

                await provider.EnumerateAsync(writer, ct).ConfigureAwait(false);
            }
            catch (GraphLimitException error)
            {
                writer.Fail("budget", ReferenceCoverage.Limited, error.Message);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                              or SqliteException
                                              or NotSupportedException or InvalidOperationException or FormatException
                                              or ArgumentException or BadImageFormatException
                                              or DllNotFoundException or EntryPointNotFoundException)
            {
                string message = error.Message.ReplaceLineEndings(" ");
                ReferenceCoverage failure = error switch
                {
                    NotSupportedException => ReferenceCoverage.Unsupported,
                    InvalidDataException or FormatException => ReferenceCoverage.Corrupt,
                    SqliteException { SqliteErrorCode: 11 or 26 } => ReferenceCoverage.Corrupt,
                    _ => ReferenceCoverage.Unavailable
                };
                writer.Fail("enumeration", failure,
                    string.IsNullOrWhiteSpace(message)
                        ? "Provider failed."
                        : message[..Math.Min(message.Length, 1024)]);
            }

            coverage.Add(provider.Domain, writer.Coverage(scope is not null));
        }

        TimeSpan enumeration = Stopwatch.GetElapsedTime(started);
        long constructing = Stopwatch.GetTimestamp();
        ResourceGraphResult result = Traverse(root, scope, observations, coverage, consistency, ct);
        GraphObservationTimings timings = new(enumeration, observations.RootCollection,
            Stopwatch.GetElapsedTime(constructing));
        if (scope is not null && consistency == GraphConsistency.Offline &&
            !result.Diagnostics.Any(static diagnostic =>
                diagnostic.Problem is GraphProblem.InconsistentSnapshot or GraphProblem.CorruptEvidence))
        {
            long sealing = Stopwatch.GetTimestamp();
            result = ReferenceObservationIdentity.Seal(result, ct);
            timings = timings with { GenerationConstruction = Stopwatch.GetElapsedTime(sealing) };
        }

        return result with { Timings = timings };
    }

    internal static void RequireIdentity(ResourceKind kind, string id)
    {
        if (kind == ResourceKind.None || !Enum.IsDefined(kind))
        {
            throw new InvalidDataException("Unknown resource identity kind.");
        }

        _ = WorkspaceIdentity.RequireText(id, 4096);
    }

    private static ResourceGraphResult Traverse(ResourceIdentity? root, GraphInspectionScope? scope,
        GraphObservations graph,
        Dictionary<StorageDomainId, ReferenceProviderCoverage> coverage, GraphConsistency consistency,
        CancellationToken ct)
    {
        List<GraphDiagnostic> diagnostics = [];
        foreach (ReferenceProviderCoverage provider in coverage.Values)
        {
            if (provider.Coverage != ReferenceCoverage.Complete &&
                !provider.Gaps.Any(gap => gap.Coverage == provider.Coverage))
            {
                diagnostics.Add(new(CoverageProblem(provider.Coverage), provider.Gaps.IsEmpty
                    ? "Provider did not explicitly certify all requested families."
                    : "Provider reported additional gaps beyond the diagnostic detail limit.", provider.Provider));
            }

            foreach (ReferenceGap gap in provider.Gaps)
            {
                diagnostics.Add(new(CoverageProblem(gap.Coverage), gap.Family + ": " + gap.Detail, provider.Provider));
            }
        }

        if (scope is not null)
        {
            foreach (ReferenceGap gap in scope.BoundaryGaps)
            {
                diagnostics.Add(new(CoverageProblem(gap.Coverage), gap.Family + ": " + gap.Detail));
            }

            foreach (StorageDomainId domain in scope.RequiredDomains.Union(
                         scope.Bindings.Select(static item => item.Domain.Id)))
            {
                if (!coverage.ContainsKey(domain))
                {
                    diagnostics.Add(new(GraphProblem.IncompleteProvider,
                        "Required authority provider missing: " + domain.Value.ToString("D")));
                }
            }
        }

        if (consistency != GraphConsistency.Offline)
        {
            diagnostics.Add(new(GraphProblem.Uncoordinated,
                "Provider observations were not coordinated under an offline boundary."));
        }

        Queue<ResourceIdentity> work = new();
        HashSet<ResourceIdentity> seen = [];
        List<InspectedReference> references = [];
        if (root is null)
        {
            seen = graph.Nodes;
            work = new(graph.Nodes);
        }
        else if (graph.Nodes.Contains(root.Value))
        {
            _ = seen.Add(root.Value);
            work.Enqueue(root.Value);
        }
        else
        {
            TargetResolution status = Resolve(ResourceTarget.From(root.Value), TargetExistence.Required, graph,
                coverage);
            diagnostics.Add(new(
                status == TargetResolution.MissingRequired ? GraphProblem.MissingRequired : GraphProblem.Unverified,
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

        ImmutableArray<ResourceOwnership> ownership =
        [
            .. graph.Ownership.Where(claim => seen.Contains(claim.Resource))
                .Distinct().OrderBy(claim => claim.Resource, IdentityOrder).ThenBy(claim => claim.Workspace.Value)
                .ThenBy(static claim => claim.Mode)
                .ThenBy(static claim => claim.Authority.Value, StringComparer.Ordinal)
        ];
        foreach (IGrouping<ResourceIdentity, ResourceOwnership> claims in ownership.GroupBy(static claim =>
                     claim.Resource))
        {
            if (claims.Any(static claim => claim.Mode == ResourceOwnershipMode.Exclusive) && claims.Count() > 1)
            {
                diagnostics.Add(new(GraphProblem.OwnershipConflict, "Conflicting ownership declarations.",
                    Resource: claims.Key));
            }
        }

        ImmutableArray<ObservedRetentionRoot> roots = ReadRoots(graph, scope, coverage, diagnostics, ct);
        return new(consistency, diagnostics.Count == 0, [.. seen.Order(IdentityOrder)],
            [
                .. references.OrderBy(item => item.Reference.Source, IdentityOrder)
                    .ThenBy(item => item.Reference.Family, StringComparer.Ordinal)
                    .ThenBy(item => item.Reference.Target.Domain?.Value)
                    .ThenBy(item => item.Reference.Target.Kind)
                    .ThenBy(item => item.Reference.Target.NativeId, StringComparer.Ordinal)
                    .ThenBy(item => item.Reference.Target.AuthorityHint, StringComparer.Ordinal)
                    .ThenBy(item => item.Reference.Semantics)
                    .ThenBy(item => item.Reference.Existence).ThenBy(item => item.Reference.Retention)
            ], ownership,
            [.. coverage.Values.OrderBy(static item => item.Domain.Value)],
            [
                .. diagnostics.OrderBy(static item => item.Problem)
                    .ThenBy(static item => item.Provider?.Value, StringComparer.Ordinal)
                    .ThenBy(static item => item.Resource.GetValueOrDefault(), IdentityOrder)
                    .ThenBy(static item => item.Detail, StringComparer.Ordinal)
            ])
        {
            Scope = scope,
            Roots = roots,
            RetentionFacts =
            [
                .. graph.Facts.Values.Where(fact => seen.Contains(fact.Resource))
                    .OrderBy(static fact => fact.Resource, IdentityOrder)
            ]
        };
    }

    private static ImmutableArray<ObservedRetentionRoot> ReadRoots(GraphObservations graph, GraphInspectionScope? scope,
        Dictionary<StorageDomainId, ReferenceProviderCoverage> coverage, List<GraphDiagnostic> diagnostics,
        CancellationToken ct)
    {
        HashSet<WorkspaceId>? selected = scope?.Workspaces.Select(static workspace => workspace.Id).ToHashSet();
        ImmutableArray<ObservedRetentionRoot>.Builder result = ImmutableArray.CreateBuilder<ObservedRetentionRoot>();
        foreach (RetentionRoot root in graph.Roots.Distinct().OrderBy(static item => item.Target.Domain?.Value)
                     .ThenBy(static item => item.Target.Kind)
                     .ThenBy(static item => item.Target.NativeId, StringComparer.Ordinal)
                     .ThenBy(static item => item.Target.AuthorityHint, StringComparer.Ordinal)
                     .ThenBy(static item => item.Evidence, IdentityOrder)
                     .ThenBy(static item => item.Kind).ThenBy(static item => item.Protection)
                     .ThenBy(static item => item.Workspace?.Value)
                     .ThenBy(static item => item.Lifecycle, StringComparer.Ordinal)
                     .ThenBy(static item => item.Reason, StringComparer.Ordinal)
                     .ThenBy(static item => item.NativeHold.GetValueOrDefault(), IdentityOrder))
        {
            ct.ThrowIfCancellationRequested();
            TargetResolution resolution = root.Workspace is { } workspace && selected?.Contains(workspace) == false
                ? TargetResolution.External
                : Resolve(root.Target, TargetExistence.Required, graph, coverage);
            if (root.NativeHold is { } hold && (resolution != TargetResolution.Resolved ||
                                                !graph.Edges.TryGetValue(hold, out List<ResourceReference>? native) ||
                                                !native.Exists(edge =>
                                                    edge.Target == root.Target && edge.Family == "document-pin" &&
                                                    edge.Semantics == ReferenceSemantics.StrongRetaining &&
                                                    edge.Retention == TargetRetention.Retained)))
            {
                resolution = TargetResolution.Unverified;
            }

            result.Add(new(root, resolution, null));
            if (resolution != TargetResolution.Resolved ||
                root.Protection is RetentionProtection.Unknown or RetentionProtection.Unresolved)
            {
                diagnostics.Add(new(GraphProblem.UnresolvedProtection, root.Reason, root.Authority, root.Evidence));
            }
        }

        return result.ToImmutable();
    }

    private static GraphProblem CoverageProblem(ReferenceCoverage coverage) => coverage switch
    {
        ReferenceCoverage.Limited => GraphProblem.Limit,
        ReferenceCoverage.Inconsistent => GraphProblem.InconsistentSnapshot,
        ReferenceCoverage.Corrupt => GraphProblem.CorruptEvidence,
        ReferenceCoverage.Unknown or ReferenceCoverage.Complete or ReferenceCoverage.Partial
            or ReferenceCoverage.Unsupported or ReferenceCoverage.Unavailable =>
            GraphProblem.IncompleteProvider,
        _ => GraphProblem.IncompleteProvider
    };

    private static TargetResolution Resolve(ResourceTarget target, TargetExistence existence, GraphObservations graph,
        Dictionary<StorageDomainId, ReferenceProviderCoverage> coverage)
    {
        return target.Domain is not { } domain
            ? TargetResolution.External
            : graph.Nodes.Contains(new(domain, target.Kind, target.NativeId))
                ? TargetResolution.Resolved
                : (existence is TargetExistence.Required or TargetExistence.Optional) &&
                  coverage.TryGetValue(domain, out ReferenceProviderCoverage? provider) &&
                  provider.CompleteResourceKinds.Contains(target.Kind)
                    ? existence == TargetExistence.Required
                        ? TargetResolution.MissingRequired
                        : TargetResolution.MissingOptional
                    : TargetResolution.Unverified;
    }

    private static void AddDiagnostics(List<GraphDiagnostic> diagnostics, ResourceReference reference,
        TargetResolution status,
        ReferenceProviderId provider)
    {
        if (reference.Semantics == ReferenceSemantics.Unknown || !Enum.IsDefined(reference.Semantics) ||
            reference.Existence == TargetExistence.Unknown || !Enum.IsDefined(reference.Existence) ||
            (reference.Semantics == ReferenceSemantics.StrongRetaining &&
             reference.Retention == TargetRetention.Unretained) ||
            (reference.Semantics is ReferenceSemantics.NonRetaining or ReferenceSemantics.DerivedIndex &&
             reference.Retention == TargetRetention.Retained))
        {
            diagnostics.Add(new(GraphProblem.UnknownSemantics, reference.Family, provider, reference.Source));
        }

        if (reference.Retention == TargetRetention.Unknown || !Enum.IsDefined(reference.Retention))
        {
            diagnostics.Add(new(GraphProblem.UnknownRetention, reference.Family, provider, reference.Source));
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
            diagnostics.Add(new(issue, reference.Family + " -> " + reference.Target.NativeId, provider,
                reference.Source));
        }
    }
}