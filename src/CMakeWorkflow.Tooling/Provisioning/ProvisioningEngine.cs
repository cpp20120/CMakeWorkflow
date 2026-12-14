using System.Collections.Immutable;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

/// <summary>Resolves trusted catalogs, validates reviewed plans, and applies provider operations.</summary>
public sealed class ProvisioningEngine
{
    private readonly ProvisioningHost host;
    private readonly Dictionary<ProvisioningProviderId, IProvisioningProvider> providers = [];
    private readonly ProvisioningCandidate[] catalog;
    private readonly string resourceDirectory;

    public ProvisioningEngine(ProvisioningHost host, IEnumerable<IProvisioningProvider> providers,
        IEnumerable<ProvisioningCandidate> catalog, string? resourceDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(host.Architecture);
        this.host = host;
        this.resourceDirectory =
            ProvisioningResources.NormalizeDirectory(resourceDirectory ?? ProvisioningResources.DefaultDirectory);

        foreach (IProvisioningProvider provider in providers)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.Id.Value);
            if (!this.providers.TryAdd(provider.Id, provider))
            {
                throw new ArgumentException($"Duplicate provisioning provider '{provider.Id.Value}'.",
                    nameof(providers));
            }
        }

        this.catalog =
        [
            .. catalog.OrderByDescending(c => c.Priority)
                .ThenBy(c => c.Provider.Value, StringComparer.Ordinal)
                .ThenBy(c => c.CandidateId, StringComparer.Ordinal)
        ];
        HashSet<(ProvisioningComponentId, ProvisioningProviderId, string)> identities = [];
        foreach (ProvisioningCandidate candidate in this.catalog)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(candidate.Component.Value);
            ArgumentException.ThrowIfNullOrWhiteSpace(candidate.CandidateId);
            ArgumentException.ThrowIfNullOrWhiteSpace(candidate.Version);
            if (!this.providers.ContainsKey(candidate.Provider) ||
                !identities.Add((candidate.Component, candidate.Provider, candidate.CandidateId)) ||
                candidate.Dependencies.IsDefault || candidate.Inputs.IsDefault || candidate.Verification.IsDefault)
            {
                throw new ArgumentException(
                    $"Unregistered, duplicate, or invalid catalog candidate '{candidate.CandidateId}'.",
                    nameof(catalog));
            }
        }
    }

    public async Task<ImmutableArray<ProvisioningInventoryItem>> DiscoverAsync(CancellationToken cancellationToken)
    {
        ImmutableArray<ProvisioningInventoryItem>.Builder inventory =
            ImmutableArray.CreateBuilder<ProvisioningInventoryItem>();
        foreach (ProvisioningCandidate candidate in catalog.Where(SupportsHost))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IProvisioningProvider provider = providers[candidate.Provider];
            inventory.Add(new(candidate, provider.Capabilities,
                await ProvisioningExecution.InspectAsync(provider, candidate, cancellationToken)));
        }

        return inventory.ToImmutable();
    }

    public async Task<ProvisioningPlan> PlanAsync(ProvisioningRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Recipe);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Recipe.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Recipe.Revision);
        if (request.OperationId == Guid.Empty || request.Requirements.IsDefaultOrEmpty)
        {
            throw new ArgumentException("An operation ID and at least one component requirement are required.",
                nameof(request));
        }

        Dictionary<ProvisioningCandidate, ProvisioningObservation> observed = [];
        ImmutableArray<ProvisioningPlanEntry>.Builder entries = ImmutableArray.CreateBuilder<ProvisioningPlanEntry>();
        foreach (ProvisioningCandidate candidate in await ResolveAsync(request, observed, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IProvisioningProvider provider = providers[candidate.Provider];
            ProvisioningObservation before = observed.TryGetValue(candidate, out ProvisioningObservation? prior)
                ? prior
                : await ProvisioningExecution.InspectAsync(provider, candidate, cancellationToken);
            ProvisioningAction? action = null;
            if (before.State == ProvisioningState.Incomplete &&
                provider.Capabilities.HasFlag(ProvisioningCapabilities.Install))
            {
                action = await provider.PlanAsync(candidate, cancellationToken);
                if (action is not null)
                {
                    ProvisioningExecution.ValidateAction(action);
                }
            }

            entries.Add(new(candidate, before, action));
        }

        return new(1, host, request, entries.ToImmutable(), resourceDirectory);
    }

    public static string ApprovalSha256(ProvisioningPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return ToolingPlanApproval.Compute(plan, ProvisioningJson.Default.ProvisioningPlan);
    }

    public async Task<ProvisioningResult> ApplyAsync(ProvisioningPlan plan, string approvedSha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedSha256);
        RequireApproval(plan, approvedSha256);
        ProvisioningResources.CheckClaim(resourceDirectory, plan.Request.OperationId, approvedSha256);
        // Derive locks from trusted providers before touching the filesystem. Check again
        // while holding the leases, since another installer may have changed the inventory.
        ProvisioningPlan current = await RequireCurrentAsync(plan, approvedSha256, cancellationToken);
        string[] resources = [.. current.Entries.SelectMany(entry => entry.Action?.ExclusiveResources ?? [])];
        using ProvisioningResources leases = await ProvisioningResources.AcquireAsync(resourceDirectory,
            resources, cancellationToken);
        if (resources.Length > 0)
        {
            current = await RequireCurrentAsync(plan, approvedSha256, cancellationToken);
        }

        ImmutableArray<ProvisioningOutcome>.Builder outcomes = ImmutableArray.CreateBuilder<ProvisioningOutcome>();
        foreach (ProvisioningPlanEntry entry in current.Entries)
        {
            ProvisioningObservation? blocker = Blocker(entry);
            if (blocker is not null)
            {
                outcomes.Add(new(entry.Candidate.Component, blocker));
            }
        }

        if (outcomes.Count > 0)
        {
            return new(outcomes.ToImmutable(), null);
        }

        // Claim the reviewed operation once, before the first side effect. A crash can
        // leave this claim behind. Reconciliation only inspects the approved operation.
        cancellationToken.ThrowIfCancellationRequested();
        ProvisioningPlanEntry? external = current.Entries.FirstOrDefault(entry =>
            entry.Action?.Recovery == ProvisioningRecovery.InspectOnly);
        if (external is not null &&
            !ProvisioningResources.TryClaim(resourceDirectory, current.Request.OperationId, approvedSha256))
        {
            return new([
                new(external.Candidate.Component,
                    new(ProvisioningState.RequiresUserAction, Diagnostic:
                        "This operation ID was already used. Reconcile the original plan before authorizing a new operation."))
            ], null);
        }

        ImmutableArray<ProvisioningInstance>.Builder instances = ImmutableArray.CreateBuilder<ProvisioningInstance>();
        foreach (ProvisioningPlanEntry entry in current.Entries)
        {
            ProvisioningCandidate candidate = entry.Candidate;
            IProvisioningProvider provider = providers[candidate.Provider];
            ProvisioningObservation outcome = entry.Action is { } action
                ? await ProvisioningExecution.ApplyAsync(provider, candidate, action, cancellationToken)
                : entry.Before;
            outcomes.Add(new(candidate.Component, outcome));
            if (outcome.State is not (ProvisioningState.Installed or ProvisioningState.AlreadySatisfied))
            {
                return new(outcomes.ToImmutable(), null);
            }

            ProvisioningInstance instance = outcome.Instance!;
            instances.Add(instance);
        }

        return new(outcomes.ToImmutable(), await BindAsync(current, instances.ToImmutable(), cancellationToken));
    }

    /// <summary>Creates a child-process binding from a fresh read-only plan whose requirements are already installed.</summary>
    public async Task<ProvisioningBinding?> BindInstalledAsync(ProvisioningRequest request,
        CancellationToken cancellationToken)
    {
        ProvisioningPlan plan = await PlanAsync(request, cancellationToken);
        return plan.Entries.Any(entry => entry.Before.Instance is null ||
                                         entry.Before.State is not (ProvisioningState.Installed
                                             or ProvisioningState.AlreadySatisfied))
            ? null
            : await BindAsync(plan, [.. plan.Entries.Select(entry => entry.Before.Instance!)], cancellationToken);
    }

    private async Task<ProvisioningBinding> BindAsync(ProvisioningPlan plan,
        ImmutableArray<ProvisioningInstance> instances,
        CancellationToken cancellationToken)
    {
        List<ProvisioningContribution> contributions = [];
        for (int i = 0; i < instances.Length; i++)
        {
            ProvisioningCandidate candidate = plan.Entries[i].Candidate;
            IProvisioningProvider provider = providers[candidate.Provider];
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.Capabilities.HasFlag(ProvisioningCapabilities.Bind))
            {
                contributions.AddRange(await provider.BindAsync(candidate, instances[i], cancellationToken));
            }
        }

        return ProvisioningBinding.Compose(host.Platform, contributions, instances);
    }

    public async Task<ImmutableArray<ProvisioningOutcome>> ReconcileAsync(ProvisioningPlan plan, string approvedSha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedSha256);
        RequireApproval(plan, approvedSha256);
        ProvisioningResources.CheckClaim(resourceDirectory, plan.Request.OperationId, approvedSha256);
        ImmutableArray<ProvisioningOutcome>.Builder outcomes = ImmutableArray.CreateBuilder<ProvisioningOutcome>();
        foreach (ProvisioningPlanEntry entry in plan.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProvisioningCandidate candidate = entry.Candidate;
            ProvisioningObservation outcome;
            // Do not re-resolve against a different provider or recipe. Permit read-only
            // reconciliation only for the exact candidate definition still registered here.
            if (!providers.TryGetValue(candidate.Provider, out IProvisioningProvider? provider) ||
                !catalog.Any(item => SameCandidate(item, candidate)))
            {
                outcome = new(ProvisioningState.Unsupported,
                    Diagnostic: "The approved provider or candidate is unavailable.");
            }
            else if (entry.Action is { } action)
            {
                outcome = provider.Capabilities.HasFlag(ProvisioningCapabilities.Reconcile)
                    ? await provider.ReconcileAsync(candidate, action, cancellationToken)
                    : new(ProvisioningState.Unsupported, Diagnostic: "The provider cannot reconcile this operation.");
                outcome = ProvisioningExecution.ValidateObservation(candidate, outcome, action);
            }
            else
            {
                outcome = await ProvisioningExecution.InspectAsync(provider, candidate, cancellationToken);
            }

            outcomes.Add(new(candidate.Component, outcome));
        }

        return outcomes.ToImmutable();
    }

    private static bool SameCandidate(ProvisioningCandidate left, ProvisioningCandidate right) =>
        left with
        {
            Dependencies = right.Dependencies,
            Inputs = right.Inputs,
            Verification = right.Verification,
            CompatibleTargets = right.CompatibleTargets
        } == right &&
        TargetsEqual(left.CompatibleTargets, right.CompatibleTargets) &&
        left.Dependencies.SequenceEqual(right.Dependencies) && left.Inputs.SequenceEqual(right.Inputs) &&
        left.Verification.SequenceEqual(right.Verification, StringComparer.Ordinal);

    private static bool TargetsEqual(ImmutableArray<ProvisioningTarget> left,
        ImmutableArray<ProvisioningTarget> right) =>
        (left.IsDefaultOrEmpty && right.IsDefaultOrEmpty) ||
        (!left.IsDefault && !right.IsDefault && left.SequenceEqual(right));

    private bool SupportsHost(ProvisioningCandidate candidate) => candidate.Host is null ||
                                                                  (candidate.Host.Platform == host.Platform &&
                                                                   string.Equals(candidate.Host.Architecture,
                                                                       host.Architecture,
                                                                       StringComparison.OrdinalIgnoreCase));

    private async Task<ImmutableArray<ProvisioningCandidate>> ResolveAsync(ProvisioningRequest request,
        Dictionary<ProvisioningCandidate, ProvisioningObservation> observed, CancellationToken cancellationToken)
    {
        Dictionary<ProvisioningComponentId, ProvisioningCandidate> chosen = [];
        string? failure = null;
        ImmutableArray<ProvisioningCandidate> ordered = [];
        return await SelectAsync(request.Requirements)
            ? ordered
            : throw new InvalidDataException(failure ?? "No compatible provisioning selection.");

        async Task<bool> SelectAsync(ImmutableArray<ProvisioningRequirement> constraints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (ProvisioningRequirement requirement in constraints)
            {
                if (chosen.TryGetValue(requirement.Component, out ProvisioningCandidate? existing) &&
                    !Matches(existing, requirement))
                {
                    failure =
                        $"Conflicting requirements for '{requirement.Component.Value}': {Describe(requirement)} conflicts with {existing.CandidateId}.";
                    return false;
                }
            }

            ProvisioningRequirement? next = constraints.Where(item => !chosen.ContainsKey(item.Component))
                .OrderBy(item => item.Component.Value, StringComparer.Ordinal).FirstOrDefault();
            if (next is null)
            {
                return TopologicalOrder(chosen, request.Requirements, out ordered, ref failure);
            }

            ProvisioningRequirement[] requirements = [.. constraints.Where(item => item.Component == next.Component)];
            ProvisioningCandidate[] options =
            [
                .. catalog.Where(candidate => SupportsHost(candidate) &&
                                              requirements.All(requirement => Matches(candidate, requirement)))
            ];
            if (options.Length == 0)
            {
                failure =
                    $"No compatible candidate on {host.Platform}/{host.Architecture} for {string.Join("; ", requirements.Select(Describe))}. Check for conflicting requirements.";
                return false;
            }

            bool fallback = requirements.Any(requirement =>
                requirement.AllowProviderFallback && requirement.PreferredProvider is not null);
            if ((request.PreferInstalled || fallback) && options.Length > 1)
            {
                foreach (ProvisioningCandidate option in options)
                {
                    if (!observed.ContainsKey(option))
                    {
                        observed.Add(option,
                            await ProvisioningExecution.InspectAsync(providers[option.Provider], option,
                                cancellationToken));
                    }
                }
            }

            foreach (ProvisioningCandidate option in options
                         .OrderByDescending(item => !fallback || CanUse(item))
                         .ThenByDescending(item =>
                             requirements.Count(requirement => requirement.PreferredProvider == item.Provider))
                         .ThenByDescending(item =>
                             request.PreferInstalled &&
                             observed.TryGetValue(item, out ProvisioningObservation? state) &&
                             state.State is ProvisioningState.AlreadySatisfied or ProvisioningState.Installed))
            {
                chosen.Add(option.Component, option);
                if (await SelectAsync(constraints.AddRange(option.Dependencies)))
                {
                    return true;
                }

                _ = chosen.Remove(option.Component);
            }

            return false;
        }

        bool CanUse(ProvisioningCandidate candidate) =>
            !observed.TryGetValue(candidate, out ProvisioningObservation? state) ||
            state.State is ProvisioningState.AlreadySatisfied or ProvisioningState.Installed ||
            (state.State == ProvisioningState.Incomplete && providers[candidate.Provider].Capabilities
                .HasFlag(ProvisioningCapabilities.Install));
    }

    private static bool TopologicalOrder(Dictionary<ProvisioningComponentId, ProvisioningCandidate> chosen,
        ImmutableArray<ProvisioningRequirement> roots, out ImmutableArray<ProvisioningCandidate> ordered,
        ref string? failure)
    {
        HashSet<ProvisioningComponentId> active = [];
        HashSet<ProvisioningComponentId> complete = [];
        ImmutableArray<ProvisioningCandidate>.Builder result = ImmutableArray.CreateBuilder<ProvisioningCandidate>();
        foreach (ProvisioningRequirement root in roots.OrderBy(item => item.Component.Value, StringComparer.Ordinal))
        {
            if (!Visit(chosen[root.Component]))
            {
                failure = $"Dependency cycle at '{root.Component.Value}'.";
                ordered = [];
                return false;
            }
        }

        ordered = result.ToImmutable();
        return true;

        bool Visit(ProvisioningCandidate candidate)
        {
            if (complete.Contains(candidate.Component))
            {
                return true;
            }

            if (!active.Add(candidate.Component) ||
                !candidate.Dependencies.OrderBy(item => item.Component.Value, StringComparer.Ordinal)
                    .All(dependency => Visit(chosen[dependency.Component])))
            {
                return false;
            }

            _ = active.Remove(candidate.Component);
            _ = complete.Add(candidate.Component);
            result.Add(candidate);
            return true;
        }
    }

    private bool Matches(ProvisioningCandidate candidate, ProvisioningRequirement requirement) =>
        candidate.Component == requirement.Component &&
        (requirement.Provider is null || candidate.Provider == requirement.Provider) &&
        (requirement.PreferredProvider is null || requirement.AllowProviderFallback ||
         candidate.Provider == requirement.PreferredProvider) &&
        (requirement.Origin is null || requirement.Origin == Origin(candidate)) &&
        (requirement.Version is null ||
         string.Equals(candidate.Version, requirement.Version, StringComparison.Ordinal)) &&
        (requirement.VersionRange is null ||
         (candidate.VersionIsExact && InRange(candidate.Version, requirement.VersionRange))) &&
        TargetMatches(requirement.Target, candidate) &&
        providers[candidate.Provider].Capabilities.HasFlag(requirement.RequiredCapabilities) &&
        (requirement.CandidateId is null ||
         string.Equals(candidate.CandidateId, requirement.CandidateId, StringComparison.Ordinal)) &&
        (requirement.RequiredVerification is not { } checks ||
         checks.All(check => candidate.Verification.Contains(check, StringComparer.Ordinal)));

    private static bool TargetMatches(ProvisioningTarget? requirement, ProvisioningCandidate candidate) =>
        requirement is null || SupportsTarget(requirement, candidate);

    private static bool SupportsTarget(ProvisioningTarget requirement, ProvisioningCandidate candidate) =>
        (candidate.Target is { } target && EqualTarget(requirement, target, candidate)) ||
        (!candidate.CompatibleTargets.IsDefaultOrEmpty &&
         candidate.CompatibleTargets.Any(item => EqualTarget(requirement, item, candidate)));

    private static bool EqualTarget(ProvisioningTarget requirement, ProvisioningTarget target,
        ProvisioningCandidate candidate) =>
        requirement.OperatingSystem == target.OperatingSystem && requirement.Architecture == target.Architecture &&
        requirement.Abi == target.Abi && (requirement.Triple is null || requirement.Triple == target.Triple ||
                                          (target.Triple is null &&
                                           candidate.Provider == ManagedArchiveProvider.ProviderId &&
                                           requirement.Triple == ManagedLinuxSdk.TargetTriple &&
                                           target.OperatingSystem == "linux"));

    private ProvisioningOrigin? Origin(ProvisioningCandidate candidate) => candidate.Origin ??
                                                                           (candidate.Provider ==
                                                                            ManagedArchiveProvider.ProviderId
                                                                               ?
                                                                               ProvisioningOrigin.Managed
                                                                               :
                                                                               providers[candidate.Provider] is
                                                                                   SystemPackageProvider
                                                                                   or VisualStudioProvisioningProvider
                                                                                   ? ProvisioningOrigin.System
                                                                                   : null);

    internal static bool InRange(string version, ProvisioningVersionRange range)
    {
        Version? minimum = ParseBound(range.MinimumInclusive);
        Version? maximum = ParseBound(range.MaximumExclusive);
        return minimum is not null && maximum is not null && minimum >= maximum
            ? throw new InvalidDataException("A version range minimum must be lower than its maximum.")
            : Version.TryParse(version, out Version? parsed) && (minimum is null || parsed >= minimum) &&
              (maximum is null || parsed < maximum);
    }

    private static Version? ParseBound(string? bound) => bound is null ? null :
        Version.TryParse(bound, out Version? version) ? version :
        throw new InvalidDataException($"Invalid numerical version bound '{bound}'.");

    private static string Describe(ProvisioningRequirement requirement) =>
        $"'{requirement.Component.Value}' (version {requirement.Version ?? "any"}, range {requirement.VersionRange}, provider {requirement.Provider?.Value ?? "any"}, origin {requirement.Origin}, candidate {requirement.CandidateId ?? "any"}, target {requirement.Target}, capabilities {requirement.RequiredCapabilities}, verification [{string.Join(", ", requirement.RequiredVerification ?? [])}])";

    private void RequireApproval(ProvisioningPlan plan, string approvedSha256)
    {
        if (!string.Equals(ApprovalSha256(plan), approvedSha256, StringComparison.OrdinalIgnoreCase) ||
            plan.SchemaVersion != 1 || plan.Host != host ||
            !string.Equals(plan.ResourceDirectory, resourceDirectory,
                host.Platform == ToolPlatform.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "Provisioning plan approval, host, resource directory, or schema does not match.");
        }
    }

    private async Task<ProvisioningPlan> RequireCurrentAsync(ProvisioningPlan plan, string approvedSha256,
        CancellationToken cancellationToken)
    {
        ProvisioningPlan current = await PlanAsync(plan.Request, cancellationToken);
        return string.Equals(ApprovalSha256(current), approvedSha256, StringComparison.OrdinalIgnoreCase)
            ? current
            : throw new InvalidDataException("Provisioning plan changed after review. Review a new plan.");
    }

    private static ProvisioningObservation? Blocker(ProvisioningPlanEntry entry)
    {
        bool satisfied = entry.Before.State is ProvisioningState.AlreadySatisfied or ProvisioningState.Installed;
        bool installable = entry.Before.State == ProvisioningState.Incomplete && entry.Action is not null;
        ProvisioningObservation unsupported =
            new(ProvisioningState.Unsupported, Diagnostic: "No supported installation action.");
        return (satisfied || installable)
            ? null
            : entry.Before.State == ProvisioningState.Incomplete
                ? unsupported
                : entry.Before;
    }
}