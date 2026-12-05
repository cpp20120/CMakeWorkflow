using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents.Tests;

internal static class WorkspaceRetentionAuthorityTests
{
    private static readonly DateTimeOffset Start = new(2031, 1, 15, 11, 0, 0, TimeSpan.Zero);

    internal static async Task RunAsync(bool measure, CancellationToken ct)
    {
        // macOS exposes /var and /tmp through symlinks; Workspace storage requires a physical path.
        DirectoryInfo temp = OperatingSystem.IsMacOS()
            ? Directory.CreateDirectory(Path.Combine("/private/tmp", "cmwf-ra-" + Guid.NewGuid().ToString("N")[..12]))
            : Directory.CreateTempSubdirectory("cmwf-retention-authority-");
        try
        {
            if (measure)
            {
                await MeasureMutationsAsync(temp.FullName, ct);
                return;
            }

            Fixture fixture = await CreateAsync(temp.FullName, ct);
            await VerifyPoliciesAsync(fixture, ct);
            await VerifySharedHoldsAsync(fixture, ct);
            await VerifyTimedRuleAsync(fixture, ct);
            await VerifyPartialMutationAsync(fixture, ct);
            await VerifyCollectorRaceAsync(fixture, ct);
            await VerifyStateModelAsync(fixture, ct);
            Console.WriteLine("Workspace retention authority, native collector fences, policy revisions, shared roots, clock faults and lease model passed.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyPoliciesAsync(Fixture f, CancellationToken ct)
    {
        RetentionPolicyId policy = new(Guid.NewGuid());
        RetentionPolicyChange draft = new(f.First, Operation(), policy, new(0), "fixture policy",
            [new(RetentionFamily.OperationEvidence, RetentionMode.Indefinite, f.Subject.Resource),
             new(RetentionFamily.TerminalResult, RetentionMode.Duration, Duration: TimeSpan.FromMinutes(10))]);
        byte[] frame = f.Catalog.PlanRetentionPolicy(draft);
        string digest = WorkspaceIdentity.Digest(frame);
        Check(frame.AsSpan().SequenceEqual(f.Catalog.PlanRetentionPolicy(draft with { Rules = [.. draft.Rules.Reverse()] })),
            "Policy intent changed with rule order.");
        RetentionMutationReceipt published = await f.Catalog.ApplyRetentionPolicyAsync(frame, digest, ct);
        Check(published.State == RetentionObligationState.Published && published.Revision == 1 &&
            published == await f.Catalog.ApplyRetentionPolicyAsync(frame, digest, ct), "Policy replay changed its receipt.");
        await RejectAsync<InvalidOperationException>(() => PublishAsync(draft with { Reason = "other intent" }), "Mutation reuse was accepted.");
        await RejectAsync<InvalidOperationException>(() => PublishAsync(draft with { Operation = Operation() }), "Stale policy publish was accepted.");

        RetentionPolicyActivation activation = new(f.First, Operation(), policy, new(1), new(0));
        RetentionPolicyActivation competitor = activation with { Operation = Operation() };
        bool[] activated = await Task.WhenAll(TryActivateAsync(activation), TryActivateAsync(competitor));
        Check(activated.Count(static success => success) == 1, "Conflicting policy activations both succeeded or neither did.");
        RetentionMutationReceipt revised = await PublishAsync(draft with
        {
            Operation = Operation(),
            ExpectedRevision = new(1),
            Rules = [new(RetentionFamily.OperationEvidence, RetentionMode.Unmanaged)]
        });
        Check(revised.Revision == 2 && f.Catalog.InspectRetention(f.First.Workspace, ct).Policies.All(static value => value.ActiveRevision.Value == 1),
            "Publishing a revision implicitly activated it.");
        _ = await f.Catalog.ActivateRetentionPolicyAsync(new(f.First, Operation(), policy, new(2), new(1)), ct);
        WorkspaceRetentionSnapshot snapshot = f.Catalog.InspectRetention(f.First.Workspace, ct);
        Check(snapshot.Policies.Length == 2 && snapshot.Policies.All(static value => value.ActiveRevision.Value == 2),
            "Activating a policy removed its immutable history.");

        async Task<RetentionMutationReceipt> PublishAsync(RetentionPolicyChange change)
        {
            byte[] planned = f.Catalog.PlanRetentionPolicy(change);
            return await f.Catalog.ApplyRetentionPolicyAsync(planned, WorkspaceIdentity.Digest(planned), ct);
        }

        async Task<bool> TryActivateAsync(RetentionPolicyActivation candidate)
        {
            try
            {
                _ = await Task.Run(() => f.Catalog.ActivateRetentionPolicyAsync(candidate, ct), ct);
                return true;
            }
            catch (Exception error) when (error is InvalidOperationException or IOException)
            {
                return false;
            }
        }
    }

    private static async Task VerifySharedHoldsAsync(Fixture f, CancellationToken ct)
    {
        FixtureClock clock = new(Start);
        RetentionPinId pin = new(Guid.NewGuid());
        RetentionLeaseId lease = new(Guid.NewGuid());
        RetentionPinRequest request = new(f.First, Operation(), pin, f.Owner, f.Subject, "independent pin");
        RetentionMutationReceipt pinned = await f.Catalog.AddRetentionPinAsync(request, ct);
        Check(pinned.State == RetentionObligationState.Effective &&
            pinned == await f.Catalog.AddRetentionPinAsync(request, ct), "Native pin did not enforce or replay.");
        string name = f.Catalog.InspectRetentionPin(f.First.Workspace, pin).NativeHoldName!;
        await RejectAsync<InvalidOperationException>(() => f.Store.UnpinAsync(name, ct), "Public Document Store pin API removed a Workspace hold.");

        RetentionLeaseRequest acquisition = new(f.Second, Operation(), lease, f.Owner, f.Subject, "independent lease", TimeSpan.FromHours(1));
        RetentionMutationReceipt acquired = await f.Catalog.AcquireRetentionLeaseAsync(acquisition, clock, ct);
        Check(acquired.State == RetentionObligationState.Effective, "Native lease hold was not enforced.");
        _ = await f.Store.CollectAsync(ct);
        Check(await f.Store.FindAsync(f.Document.Id, ct) is not null, "Collector removed effectively pinned document evidence.");

        RetentionHoldChange release = new(f.First, Operation(), f.Owner, 1);
        Check((await f.Catalog.ReleaseRetentionPinAsync(pin, release, ct)).State == RetentionObligationState.Released,
            "Workspace A release did not reconcile.");
        _ = await f.Store.CollectAsync(ct);
        Check(await f.Store.FindAsync(f.Document.Id, ct) is not null, "Workspace A release revoked Workspace B's native hold.");

        clock.Utc = Start.AddHours(-1);
        RetentionHoldChange renewal = new(f.Second, Operation(), f.Owner, 1);
        Check(f.Catalog.InspectRetentionLease(f.Second.Workspace, lease).ExpirationAt(clock.Utc) == RetentionExpiration.ClockUncertain,
            "Clock rollback was presented as a verified expiration.");
        await RejectAsync<InvalidOperationException>(() => f.Catalog.RenewRetentionLeaseAsync(lease, renewal, TimeSpan.FromHours(1), clock, ct),
            "Lease renewed under a rolled-back clock.");
        clock.Utc = Start.AddDays(40);
        Check(f.Catalog.InspectRetentionLease(f.Second.Workspace, lease).ExpirationAt(clock.Utc) == RetentionExpiration.Elapsed,
            "Elapsed wall-clock deadline is not visible.");
        _ = await f.Store.CollectAsync(ct);
        Check(await f.Store.FindAsync(f.Document.Id, ct) is not null, "A forward clock jump removed a native lease hold.");
        await f.Store.PinAsync("native-recovery", f.Document.Id, ct);

        RetentionMutationReceipt renewed = await f.Catalog.RenewRetentionLeaseAsync(lease, renewal, TimeSpan.FromMinutes(1), clock, ct);
        clock.Utc = clock.Utc.AddMinutes(1);
        Check(renewed == await f.Catalog.RenewRetentionLeaseAsync(lease, renewal, TimeSpan.FromMinutes(1), clock, ct) &&
            f.Catalog.InspectRetentionLease(f.Second.Workspace, lease).ExpirationAt(clock.Utc) == RetentionExpiration.Elapsed,
            "Lost renewal response changed its durable result or the expiration boundary.");
        await RejectAsync<InvalidOperationException>(() => f.Catalog.ReleaseRetentionLeaseAsync(lease,
            new(f.Second, Operation(), f.Owner, 1), clock, ct), "Stale holder released the renewed lease.");
        await RejectAsync<InvalidOperationException>(() => f.Catalog.ReleaseRetentionLeaseAsync(lease,
            new(f.Second, Operation(), new(Guid.NewGuid()), 2), clock, ct), "A different holder released the lease.");
        _ = await f.Catalog.ReleaseRetentionLeaseAsync(lease, new(f.Second, Operation(), f.Owner, 2), clock, ct);
        _ = await f.Store.CollectAsync(ct);
        Check(await f.Store.FindAsync(f.Document.Id, ct) is not null, "Independent native recovery pin was revoked.");
        await VerifyGraphAsync(f, clock.Utc, ct);
    }

    private static async Task VerifyGraphAsync(Fixture f, DateTimeOffset utc, CancellationToken ct)
    {
        WorkspaceRetentionSnapshot snapshot = f.Catalog.ReadRetentionAuthority([f.First.Workspace, f.Second.Workspace], 200, 1_000_000, ct)!;
        WorkspaceDescriptor first = f.Catalog.Inspect(f.First.Workspace);
        WorkspaceDescriptor second = f.Catalog.Inspect(f.Second.Workspace);
        WorkspaceGraphScope graphScope = f.Catalog.ReadGraphScope(first.Id);
        StorageDomainId authority = graphScope.CatalogDomain;
        GraphInspectionScope scope = new(snapshot.Catalog, [first, second], [.. f.Catalog.ListStorage(first.Id), .. f.Catalog.ListStorage(second.Id)],
            [authority, f.Domain.Id], [new("fixture-open-provider", ReferenceCoverage.Partial, "Independent consumer could not be enumerated.")], true)
        {
            RetentionAuthoritySha256 = snapshot.Sha256
        };
        ResourceIdentity target = f.Subject.Resource;
        ResourceIdentity unrelated = new(f.Domain.Id, ResourceKind.Blob, "unrelated");
        ResourceGraphResult graph = await ResourceGraphResolver.ObserveAsync(scope, [
            new Provider(authority, "workspace-catalog-2", writer =>
            {
                writer.AddResource(graphScope.Root);
                writer.AddResource(new(authority, ResourceKind.Workspace, WorkspaceIdentity.Encode(second.Id.Value)));
                WorkspaceCatalog.ProjectRetentionRoots(snapshot, authority, writer);
                writer.CompleteKind(ResourceKind.Workspace);
            }),
            new Provider(f.Domain.Id, f.Domain.Schema, writer =>
            {
                writer.AddResource(target);
                writer.AddResource(unrelated);
                writer.AddRetentionFact(new(target, RetentionFamily.OperationEvidence));
                writer.DeclareRoot(new(ResourceTarget.From(target), target, writer.Authority, RetentionRootKind.RecoveryEvidence,
                    RetentionProtection.Recovery, "independent recovered fixture", "dispatch_authorized"));
                writer.CompleteKind(ResourceKind.Document);
                writer.CompleteKind(ResourceKind.Blob);
            })], GraphConsistency.Offline, ct: ct);
        RetentionEvaluation result = RetentionPolicyEvaluator.Evaluate(graph, snapshot, utc, target, ct);
        Check(result.Generation is not null && result.Reachability.Explanation?.Classification == RetentionClassification.Protected &&
            result.Reachability.Resources.Single(row => row.Resource == unrelated).Classification == RetentionClassification.Indeterminate &&
            result.Decisions.Any(static decision => decision.State == RetentionDecisionState.Unmanaged &&
                decision.ObservedProtection == RetentionClassification.Protected),
            "Weak policy or incomplete authority canceled the independent recovery root.");
        Check(RetentionPolicyEvaluator.Evaluate(graph, snapshot, utc.AddMinutes(1), ct: ct).Generation != result.Generation &&
            result.AuthoritySha256 == graph.Generation?.Sha256, "Evaluation time was confused with authority identity.");
        WorkspaceRetentionSnapshot edited = snapshot with { Pins = [] };
        Check(RetentionPolicyEvaluator.Evaluate(graph, edited, utc, ct: ct).Generation is null, "Edited authority was accepted.");
    }

    private static async Task VerifyPartialMutationAsync(Fixture f, CancellationToken ct)
    {
        RetentionPinRequest request = new(f.First, Operation(), new(Guid.NewGuid()), f.Owner, f.Subject, "interrupted native pin");
        WorkspaceCatalog interrupted = new(f.Catalog.DirectoryPath, static (boundary, _) => boundary == "retention-after-enforcement"
            ? Task.FromException(new IOException("fixture interrupted native pin")) : Task.CompletedTask);
        await RejectAsync<IOException>(() => interrupted.AddRetentionPinAsync(request, ct), "Native interruption did not surface.");
        Check(f.Catalog.InspectRetentionMutation(f.First.Workspace, request.Operation).State == RetentionObligationState.EnforcementPending,
            "Uncertain native effect became a completed receipt.");
        Check((await f.Catalog.ReconcileRetentionAsync(f.First.Workspace, request.Operation, ct)).State == RetentionObligationState.Effective,
            "Reconciliation did not converge after native pin commit.");
        RetentionPinRequest unsupported = request with
        {
            Operation = Operation(),
            Pin = new(Guid.NewGuid()),
            Subject = new(new(f.Domain.Id, ResourceKind.Blob, f.Document.Blob.Value))
        };
        Check((await f.Catalog.AddRetentionPinAsync(unsupported, ct)).State == RetentionObligationState.Unresolved,
            "Unsupported Blob declaration claimed effective storage protection.");
        Check((await f.Catalog.ReleaseRetentionPinAsync(unsupported.Pin, new(f.First, Operation(), f.Owner, 1), ct)).State == RetentionObligationState.Released,
            "An unenforceable obligation could not be closed explicitly.");
    }

    private static async Task VerifyTimedRuleAsync(Fixture f, CancellationToken ct)
    {
        RetentionPolicyId id = new(Guid.NewGuid());
        byte[] frame = f.Catalog.PlanRetentionPolicy(new(f.Second, Operation(), id, new(0), "terminal rule",
            [new(RetentionFamily.TerminalResult, RetentionMode.Duration, Duration: TimeSpan.FromMinutes(10))]));
        _ = await f.Catalog.ApplyRetentionPolicyAsync(frame, WorkspaceIdentity.Digest(frame), ct);
        _ = await f.Catalog.ActivateRetentionPolicyAsync(new(f.Second, Operation(), id, new(1), new(0)), ct);
        WorkspaceRetentionSnapshot inventory = f.Catalog.InspectRetention(f.Second.Workspace, ct);
        ResourceIdentity terminal = new(f.Domain.Id, ResourceKind.Document, "terminal");
        ResourceIdentity unbound = new(f.Domain.Id, ResourceKind.Document, "unbound-terminal");
        ResourceIdentity operation = new(f.Domain.Id, ResourceKind.Operation, "operation");
        GraphInspectionScope scope = new(inventory.Catalog, [f.Catalog.Inspect(f.Second.Workspace)],
            f.Catalog.ListStorage(f.Second.Workspace), [f.Domain.Id], [])
        {
            RetentionAuthoritySha256 = inventory.Sha256
        };
        ResourceGraphResult graph = await ResourceGraphResolver.ObserveAsync(scope, [
            new Provider(f.Domain.Id, f.Domain.Schema, writer =>
            {
                writer.AddResource(terminal);
                writer.AddResource(unbound);
                writer.AddResource(operation);
                writer.AddRetentionFact(new(terminal, RetentionFamily.TerminalResult, Start));
                writer.AddRetentionFact(new(unbound, RetentionFamily.TerminalResult, Start));
                writer.AddReference(GraphReferences.Retain(operation, terminal, "terminal-report"));
                writer.AddReference(GraphReferences.Observe(terminal, operation, "report-origin-operation"));
                writer.DeclareRoot(new(ResourceTarget.From(operation), operation, writer.Authority, RetentionRootKind.RecoveryEvidence,
                    RetentionProtection.Recovery, "independent recovery dependency", "protected"));
                writer.CompleteKind(ResourceKind.Document);
                writer.CompleteKind(ResourceKind.Operation);
            })], GraphConsistency.Offline, ct: ct);
        RetentionEvaluation before = RetentionPolicyEvaluator.Evaluate(graph, inventory, Start.AddMinutes(9), terminal, ct);
        RetentionEvaluation after = RetentionPolicyEvaluator.Evaluate(graph, inventory, Start.AddMinutes(10), terminal, ct);
        Check(before.Decisions.Single(row => row.Resource == terminal).State == RetentionDecisionState.Required &&
            after.Decisions.Single(row => row.Resource == terminal).State == RetentionDecisionState.Elapsed &&
            after.Decisions.Single(row => row.Resource == unbound).State == RetentionDecisionState.Indeterminate &&
            after.Reachability.Explanation?.Classification == RetentionClassification.Protected,
            "The policy window did not use the verified completion or eclipsed independent recovery protection.");
    }

    private static async Task VerifyStateModelAsync(Fixture f, CancellationToken ct)
    {
        FixtureClock clock = new(Start);
        for (int seed = 0; seed < 8; seed++)
        {
            RetentionLeaseId[] ids = [new(Guid.NewGuid()), new(Guid.NewGuid()), new(Guid.NewGuid())];
            (long Revision, DateTimeOffset Deadline, bool Released)[] model = new (long, DateTimeOffset, bool)[ids.Length];
            for (int step = 0; step < 18; step++)
            {
                byte[] choice = SHA256.HashData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{seed}/{step}")));
                int i = choice[0] % ids.Length;
                TimeSpan ttl = TimeSpan.FromMinutes((choice[1] % 9) + 1);
                clock.Utc = clock.Utc.AddMinutes(choice[2] % 5);
                (long revision, DateTimeOffset deadline, bool released) = model[i];
                if (revision == 0)
                {
                    _ = await f.Catalog.AcquireRetentionLeaseAsync(new(f.Second, Operation(), ids[i], f.Owner, f.Subject, "model", ttl), clock, ct);
                    model[i] = (1, clock.Utc + ttl, false);
                }
                else if (!released && (step < 12 || choice[3] % 2 == 0))
                {
                    _ = await f.Catalog.RenewRetentionLeaseAsync(ids[i], new(f.Second, Operation(), f.Owner, revision), ttl, clock, ct);
                    model[i] = (revision + 1, clock.Utc + ttl, false);
                }
                else if (!released)
                {
                    _ = await f.Catalog.ReleaseRetentionLeaseAsync(ids[i], new(f.Second, Operation(), f.Owner, revision), clock, ct);
                    model[i] = (revision + 1, deadline, true);
                }

                RetentionObligation actual = f.Catalog.InspectRetentionLease(f.Second.Workspace, ids[i]);
                bool actualReleased = actual.State == RetentionObligationState.Released;
                Check(actual.Revision == model[i].Revision && actual.Expires == model[i].Deadline &&
                    actualReleased == model[i].Released &&
                    actual.ExpirationAt(clock.Utc) == (clock.Utc >= model[i].Deadline ? RetentionExpiration.Elapsed : RetentionExpiration.Active),
                    "Lease state differs from the seeded transition model.");
            }
        }
    }

    private static async Task VerifyCollectorRaceAsync(Fixture f, CancellationToken ct)
    {
        DocumentDescriptor candidate = await f.Store.PublishAsync(new WorkflowDocument
        {
            SchemaVersion = 2,
            Contexts = { ["tree"] = new() { BuildDirectory = "collector-race", Mode = "adopt" } },
            Nodes = [new() { Id = "compile", Kind = "invoke", Context = "tree", Target = "compile" }]
        }, ct);
        RetentionPinRequest pin = new(f.First, Operation(), new(Guid.NewGuid()), f.Owner,
            new(new(f.Domain.Id, ResourceKind.Document, candidate.Id.Value)), "collector race");
        Task<RetentionMutationReceipt> activation = Task.Run(() => f.Catalog.AddRetentionPinAsync(pin, ct), ct);
        Task collection = Task.Run(() => f.Store.CollectAsync(ct), ct);
        await Task.WhenAll(activation, collection);
        RetentionMutationReceipt receipt = await activation;
        DocumentDescriptor? bytes = await f.Store.FindAsync(candidate.Id, ct);
        Check((receipt.State == RetentionObligationState.Effective && bytes is not null) ||
            (receipt.State == RetentionObligationState.Unresolved && bytes is null),
            "The existing collector won against a pin that claimed effective native enforcement.");
    }

    private static async Task MeasureMutationsAsync(string root, CancellationToken ct)
    {
        Fixture f = await CreateAsync(root, ct);
        FixtureClock clock = new(Start);
        const int count = 64;
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            _ = await f.Catalog.AddRetentionPinAsync(new(f.First, Operation(), new(Guid.NewGuid()), f.Owner, f.Subject, "measurement"), ct);
        }
        TimeSpan pinTime = Stopwatch.GetElapsedTime(started);
        started = Stopwatch.GetTimestamp();
        _ = f.Catalog.InspectRetention(f.First.Workspace, ct);
        TimeSpan pinInventory = Stopwatch.GetElapsedTime(started);
        RetentionLeaseId[] ids = [.. Enumerable.Range(0, count).Select(static _ => new RetentionLeaseId(Guid.NewGuid()))];
        foreach (RetentionLeaseId id in ids)
        {
            _ = await f.Catalog.AcquireRetentionLeaseAsync(new(f.Second, Operation(), id, f.Owner, f.Subject, "measurement", TimeSpan.FromHours(1)), clock, ct);
        }
        started = Stopwatch.GetTimestamp();
        _ = f.Catalog.InspectRetention(f.Second.Workspace, ct);
        TimeSpan leaseInventory = Stopwatch.GetElapsedTime(started);
        List<double> renewal = [];
        TimeSpan transaction = TimeSpan.Zero;
        long transactionStarted = 0;
        WorkspaceCatalog measured = new(f.Catalog.DirectoryPath, (boundary, _) =>
        {
            if (boundary is "retention-before-intent" or "retention-before-finalization")
            {
                transactionStarted = Stopwatch.GetTimestamp();
            }
            else if (boundary is "retention-after-intent" or "retention-after-finalization")
            {
                transaction += Stopwatch.GetElapsedTime(transactionStarted);
            }
            return Task.CompletedTask;
        });
        foreach (RetentionLeaseId id in ids)
        {
            started = Stopwatch.GetTimestamp();
            _ = await measured.RenewRetentionLeaseAsync(id, new(f.Second, Operation(), f.Owner, 1), TimeSpan.FromHours(2), clock, ct);
            renewal.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        RetentionPinRequest request = new(f.First, Operation(), new(Guid.NewGuid()), f.Owner, f.Subject, "measured reconciliation");
        WorkspaceCatalog crashed = new(f.Catalog.DirectoryPath, static (boundary, _) => boundary == "retention-after-enforcement"
            ? Task.FromException(new IOException("fixture interruption")) : Task.CompletedTask);
        await RejectAsync<IOException>(() => crashed.AddRetentionPinAsync(request, ct), "Expected interruption.");
        started = Stopwatch.GetTimestamp();
        _ = await f.Catalog.ReconcileRetentionAsync(f.First.Workspace, request.Operation, ct);
        TimeSpan reconciliation = Stopwatch.GetElapsedTime(started);
        using Process process = Process.GetCurrentProcess();
        double[] sorted = [.. renewal.Order()];
        Console.WriteLine(FormattableString.Invariant($"count={count} pinTotalMs={pinTime.TotalMilliseconds:F3} pinInventoryMs={pinInventory.TotalMilliseconds:F3} leaseInventoryMs={leaseInventory.TotalMilliseconds:F3} renewalP50Ms={sorted[sorted.Length / 2]:F3} renewalP95Ms={sorted[(int)(sorted.Length * 0.95)]:F3} sqliteRenewalAverageMs={transaction.TotalMilliseconds / count:F3} reconcileMs={reconciliation.TotalMilliseconds:F3} managedBytes={GC.GetTotalAllocatedBytes(true) - allocated} rssBytes={process.WorkingSet64} peakRssBytes={process.PeakWorkingSet64}"));
    }

    private static async Task<Fixture> CreateAsync(string root, CancellationToken ct)
    {
        WorkspaceCatalog catalog = new(Path.Combine(root, "catalog"));
        TenantId tenant = new(Guid.NewGuid());
        PrincipalId owner = new(Guid.NewGuid());
        WorkspaceId first = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "pin owner", ct)).Descriptor.Id;
        WorkspaceId second = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "lease owner", ct)).Descriptor.Id;
        string path = Path.Combine(root, "documents");
        DocumentStore store = await DocumentStore.OpenProductionStoreAsync(path, ct);
        DocumentDescriptor document = await store.PublishAsync(new WorkflowDocument
        {
            SchemaVersion = 2,
            Contexts = { ["tree"] = new() { BuildDirectory = "build", Mode = "adopt" } },
            Nodes = [new() { Id = "compile", Kind = "invoke", Context = "tree", Target = "compile" }]
        }, ct);
        WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, path, "document-catalog-2",
            WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Shared, "fixture sharing");
        _ = await catalog.RegisterAsync(Guid.NewGuid(), first, new(1), new(Guid.NewGuid()), domain, ct);
        _ = await catalog.RegisterAsync(Guid.NewGuid(), second, new(1), new(Guid.NewGuid()), domain, ct);
        catalog.UpgradeRetention(ct);
        catalog.UpgradeRetention(ct);
        return new(catalog, store, document, domain, new(first, new(2)), new(second, new(2)), owner, new(new(domain.Id, ResourceKind.Document, document.Id.Value)));
    }

    private static RetentionMutationId Operation() => new(Guid.NewGuid());

    private static async Task RejectAsync<T>(Func<Task> run, string message) where T : Exception
    {
        try
        {
            await run();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed record Fixture(WorkspaceCatalog Catalog, DocumentStore Store, DocumentDescriptor Document, WorkspaceStorageDomain Domain,
        RetentionScope First, RetentionScope Second, PrincipalId Owner, RetentionSubject Subject);

    private sealed class FixtureClock(DateTimeOffset utc) : TimeProvider
    {
        public DateTimeOffset Utc { get; set; } = utc;
        public override DateTimeOffset GetUtcNow() => Utc;
    }

    private sealed class Provider(StorageDomainId domain, string schema, Action<ResourceGraphWriter> read) : IResourceReferenceProvider
    {
        public StorageDomainId Domain => domain;
        public ReferenceProviderId Id => new("retention-fixture");
        public string Schema => schema;
        public string ConsistencyBoundary => "fixture inventory";
        public ValueTask EnumerateAsync(ResourceGraphWriter writer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            read(writer);
            writer.CompleteReferences();
            writer.CompleteRoots();
            return ValueTask.CompletedTask;
        }
    }
}
