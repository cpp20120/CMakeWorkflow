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
        this.resourceDirectory = ProvisioningResources.NormalizeDirectory(resourceDirectory ?? ProvisioningResources.DefaultDirectory);

        foreach (IProvisioningProvider provider in providers)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.Id.Value);
            if (!this.providers.TryAdd(provider.Id, provider))
            {
                throw new ArgumentException($"Duplicate provisioning provider '{provider.Id.Value}'.", nameof(providers));
            }
        }

        this.catalog = [.. catalog.OrderByDescending(c => c.Priority)
            .ThenBy(c => c.Provider.Value, StringComparer.Ordinal).ThenBy(c => c.CandidateId, StringComparer.Ordinal)];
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
                throw new ArgumentException($"Unregistered, duplicate, or invalid catalog candidate '{candidate.CandidateId}'.", nameof(catalog));
            }
        }
    }

    public async Task<ImmutableArray<ProvisioningInventoryItem>> DiscoverAsync(CancellationToken cancellationToken)
    {
        ImmutableArray<ProvisioningInventoryItem>.Builder inventory = ImmutableArray.CreateBuilder<ProvisioningInventoryItem>();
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
            throw new ArgumentException("An operation ID and at least one component requirement are required.", nameof(request));
        }

        ImmutableArray<ProvisioningPlanEntry>.Builder entries = ImmutableArray.CreateBuilder<ProvisioningPlanEntry>();
        foreach (ProvisioningCandidate candidate in Resolve(request.Requirements))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IProvisioningProvider provider = providers[candidate.Provider];
            ProvisioningObservation before = await ProvisioningExecution.InspectAsync(provider, candidate, cancellationToken);
            ProvisioningAction? action = null;
            if (before.State == ProvisioningState.Incomplete && provider.Capabilities.HasFlag(ProvisioningCapabilities.Install))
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
            return new([new(external.Candidate.Component,
                new(ProvisioningState.RequiresUserAction, Diagnostic:
                    "This operation ID was already used. Reconcile the original plan before authorizing a new operation."))], null);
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

        List<ProvisioningContribution> contributions = [];
        for (int i = 0; i < instances.Count; i++)
        {
            ProvisioningCandidate candidate = current.Entries[i].Candidate;
            IProvisioningProvider provider = providers[candidate.Provider];
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.Capabilities.HasFlag(ProvisioningCapabilities.Bind))
            {
                contributions.AddRange(await provider.BindAsync(candidate, instances[i], cancellationToken));
            }
        }

        return new(outcomes.ToImmutable(), ProvisioningBinding.Compose(host.Platform, contributions, instances.ToImmutable()));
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
                outcome = new(ProvisioningState.Unsupported, Diagnostic: "The approved provider or candidate is unavailable.");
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
        left with { Dependencies = right.Dependencies, Inputs = right.Inputs, Verification = right.Verification } == right &&
        left.Dependencies.SequenceEqual(right.Dependencies) && left.Inputs.SequenceEqual(right.Inputs) &&
        left.Verification.SequenceEqual(right.Verification, StringComparer.Ordinal);

    private bool SupportsHost(ProvisioningCandidate candidate) => candidate.Host is null || candidate.Host == host;

    private ImmutableArray<ProvisioningCandidate> Resolve(ImmutableArray<ProvisioningRequirement> requirements)
    {
        Dictionary<ProvisioningComponentId, ProvisioningCandidate> chosen = [];
        HashSet<ProvisioningComponentId> active = [];
        ImmutableArray<ProvisioningCandidate>.Builder ordered = ImmutableArray.CreateBuilder<ProvisioningCandidate>();
        foreach (ProvisioningRequirement requirement in requirements.OrderBy(r => r.Component.Value, StringComparer.Ordinal))
        {
            Visit(requirement);
        }

        return ordered.ToImmutable();

        void Visit(ProvisioningRequirement requirement)
        {
            if (active.Contains(requirement.Component))
            {
                throw new InvalidDataException($"Dependency cycle at '{requirement.Component.Value}'.");
            }

            // Root constraints are known ahead of selection. A conflicting
            // constraint from a transitive branch requires explicit selection.
            if (chosen.TryGetValue(requirement.Component, out ProvisioningCandidate? existing))
            {
                if (!Matches(existing, requirement))
                {
                    throw new InvalidDataException($"Conflicting requirements for '{requirement.Component.Value}': selected '{existing.Provider.Value}/{existing.CandidateId}' conflicts with {Describe(requirement)}.");
                }

                return;
            }

            ProvisioningCandidate candidate = catalog.FirstOrDefault(c => SupportsHost(c) && Matches(c, requirement) &&
                requirements.Where(r => r.Component == c.Component).All(r => Matches(c, r)))
                ?? throw new InvalidDataException($"No compatible candidate for {Describe(requirement)} on {host.Platform}/{host.Architecture}. Check for conflicting requirements.");
            chosen.Add(requirement.Component, candidate);
            _ = active.Add(requirement.Component);
            foreach (ProvisioningRequirement dependency in candidate.Dependencies.OrderBy(r => r.Component.Value, StringComparer.Ordinal))
            {
                Visit(dependency);
            }

            _ = active.Remove(requirement.Component);
            ordered.Add(candidate);
        }
    }

    private bool Matches(ProvisioningCandidate candidate, ProvisioningRequirement requirement) =>
        candidate.Component == requirement.Component &&
        (requirement.Provider is null || candidate.Provider == requirement.Provider) &&
        (requirement.Version is null || string.Equals(candidate.Version, requirement.Version, StringComparison.Ordinal)) &&
        (requirement.Target is null || requirement.Target == candidate.Target) &&
        providers[candidate.Provider].Capabilities.HasFlag(requirement.RequiredCapabilities) &&
        (requirement.CandidateId is null || string.Equals(candidate.CandidateId, requirement.CandidateId, StringComparison.Ordinal)) &&
        (requirement.RequiredVerification is not { } checks ||
            checks.All(check => candidate.Verification.Contains(check, StringComparer.Ordinal)));

    private static string Describe(ProvisioningRequirement requirement) =>
        $"'{requirement.Component.Value}' (version {requirement.Version ?? "any"}, provider {requirement.Provider?.Value ?? "any"}, candidate {requirement.CandidateId ?? "any"}, target {requirement.Target?.ToString() ?? "any"}, capabilities {requirement.RequiredCapabilities}, verification [{string.Join(", ", requirement.RequiredVerification ?? [])}])";

    private void RequireApproval(ProvisioningPlan plan, string approvedSha256)
    {
        if (!string.Equals(ApprovalSha256(plan), approvedSha256, StringComparison.OrdinalIgnoreCase) ||
            plan.SchemaVersion != 1 || plan.Host != host ||
            !string.Equals(plan.ResourceDirectory, resourceDirectory,
                host.Platform == ToolPlatform.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException("Provisioning plan approval, host, resource directory, or schema does not match.");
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
        ProvisioningObservation unsupported = new(ProvisioningState.Unsupported, Diagnostic: "No supported installation action.");
        return (satisfied || installable)
            ? null
            : entry.Before.State == ProvisioningState.Incomplete ? unsupported : entry.Before;
    }
}
