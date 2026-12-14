using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Commands;

internal static class WorkspaceRetentionCommand
{
    internal static Task<int> ExecuteAsync(WorkspaceCatalog catalog, string[] arguments, CancellationToken ct) =>
        arguments switch
        {
            ["migrate", "--offline"] => Task.FromResult(Upgrade(catalog, ct)),
            ["policy", "list", string workspace] => Task.FromResult(Write(
                new(1, catalog.InspectRetention(Workspace(workspace), ct).Policies),
                WorkspaceRetentionJson.Default.PolicyListProjection)),
            ["policy", "inspect", string workspace, string policy, .. string[] revision] when revision.Length <= 1 =>
                Task.FromResult(InspectPolicy(catalog, workspace, policy, revision.FirstOrDefault(), ct)),
            [
                    "policy", "plan", string workspace, string policy, string spec, string plan,
                    "--workspace-revision", string workspaceRevision, "--revision", string expected, "--operation",
                    string operation
                ] =>
                PlanAsync(catalog, Scope(workspace, workspaceRevision), new(Id(policy)), Number(expected),
                    Mutation(operation), spec, plan, ct),
            ["policy", "apply", string plan, "--plan-sha", string sha] => ApplyAsync(catalog, plan, sha, ct),
            [
                    "policy", "activate", string workspace, string policy, string revision, "--expect-active",
                    string active,
                    "--workspace-revision", string workspaceRevision, "--operation", string operation
                ] =>
                ReplyAsync(catalog.ActivateRetentionPolicyAsync(new(Scope(workspace, workspaceRevision),
                    Mutation(operation),
                    new(Id(policy)), new(Number(revision)), new(Number(active))), ct)),
            [
                    "pin", "add", string workspace, string domain, string kind, string target, "--pin", string pin,
                    "--owner", string owner,
                    "--workspace-revision", string workspaceRevision, "--operation", string operation, "--reason",
                    string reason
                ] =>
                ReplyAsync(catalog.AddRetentionPinAsync(new(Scope(workspace, workspaceRevision), Mutation(operation),
                    new(Id(pin)), new(Id(owner)), Subject(domain, kind, target), reason), ct)),
            [
                    "lease", "acquire", string workspace, string domain, string kind, string target, "--lease",
                    string lease, "--ttl", string ttl,
                    "--owner", string owner, "--workspace-revision", string workspaceRevision, "--operation",
                    string operation, "--reason", string reason
                ] =>
                ReplyAsync(catalog.AcquireRetentionLeaseAsync(new(Scope(workspace, workspaceRevision),
                    Mutation(operation), new(Id(lease)),
                    new(Id(owner)), Subject(domain, kind, target), reason, Duration(ttl)), ct: ct)),
            [
                    "pin", "release", string workspace, string pin, "--owner", string owner, "--revision",
                    string revision,
                    "--workspace-revision", string workspaceRevision, "--operation", string operation
                ] =>
                ReplyAsync(catalog.ReleaseRetentionPinAsync(new(Id(pin)),
                    Change(workspace, workspaceRevision, operation, owner, revision), ct)),
            [
                    "lease", "release", string workspace, string lease, "--owner", string owner, "--revision",
                    string revision,
                    "--workspace-revision", string workspaceRevision, "--operation", string operation
                ] =>
                ReplyAsync(catalog.ReleaseRetentionLeaseAsync(new(Id(lease)),
                    Change(workspace, workspaceRevision, operation, owner, revision), ct: ct)),
            [
                    "lease", "renew", string workspace, string lease, "--ttl", string ttl, "--owner", string owner,
                    "--revision", string revision,
                    "--workspace-revision", string workspaceRevision, "--operation", string operation
                ] =>
                ReplyAsync(catalog.RenewRetentionLeaseAsync(new(Id(lease)),
                    Change(workspace, workspaceRevision, operation, owner, revision), Duration(ttl), ct: ct)),
            ["pin" or "lease", "list", string workspace] => Task.FromResult(ListHolds(catalog, workspace,
                arguments[0] == "pin", ct)),
            ["pin", "inspect", string workspace, string pin] =>
                Task.FromResult(InspectHold(catalog.InspectRetentionPin(Workspace(workspace), new(Id(pin))))),
            ["lease", "inspect", string workspace, string lease] =>
                Task.FromResult(InspectHold(catalog.InspectRetentionLease(Workspace(workspace), new(Id(lease))))),
            ["mutation", "inspect", string workspace, string operation] =>
                Task.FromResult(Write(
                    new(1, catalog.InspectRetentionMutation(Workspace(workspace), Mutation(operation))),
                    WorkspaceRetentionJson.Default.MutationProjection)),
            ["reconcile", string workspace, string operation] => ReplyAsync(
                catalog.ReconcileRetentionAsync(Workspace(workspace), Mutation(operation), ct)),
            _ => Task.FromResult(CliUsage.Write())
        };

    private static int Upgrade(WorkspaceCatalog catalog, CancellationToken ct)
    {
        catalog.UpgradeRetention(ct);
        return Write(new(2), WorkspaceRetentionJson.Default.MigrateProjection);
    }

    private static async Task<int> PlanAsync(WorkspaceCatalog catalog, RetentionScope scope, RetentionPolicyId policy,
        long expected,
        RetentionMutationId operation, string specification, string destination, CancellationToken ct)
    {
        byte[] bytes = await ReadBoundedAsync(specification, ct);
        PolicySpecification spec =
            JsonSerializer.Deserialize(bytes, WorkspaceRetentionJson.Default.PolicySpecification) ??
            throw new InvalidDataException("Retention policy specification is empty.");
        byte[] frame =
            catalog.PlanRetentionPolicy(new(scope, operation, policy, new(expected), spec.Reason, spec.Rules));
        string path = WorkspaceStorageProbe.Canonical(destination);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await DurableByteWriter.WriteAsync(temporary, frame, ct);
            DurableByteWriter.PublishNewFile(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }

        return Write(new(1, path, WorkspaceIdentity.Digest(frame)), WorkspaceRetentionJson.Default.PlanProjection);
    }

    private static async Task<int>
        ApplyAsync(WorkspaceCatalog catalog, string plan, string sha, CancellationToken ct) =>
        await ReplyAsync(catalog.ApplyRetentionPolicyAsync(await ReadBoundedAsync(plan, ct), sha, ct));

    private static async Task<byte[]> ReadBoundedAsync(string path, CancellationToken ct)
    {
        await using FileStream stream = new(WorkspaceStorageProbe.Canonical(path), FileMode.Open, FileAccess.Read,
            FileShare.Read);
        const int maximum = 256 * 1024;
        if (stream.Length is < 1 or > maximum)
        {
            throw new InvalidDataException("Retention input exceeds the approved frame budget or is empty.");
        }

        byte[] bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    private static int InspectPolicy(WorkspaceCatalog catalog, string workspace, string policy, string? revision,
        CancellationToken ct)
    {
        RetentionPolicyId id = new(Id(policy));
        WorkspaceRetentionSnapshot snapshot = catalog.InspectRetention(Workspace(workspace), ct);
        long? expected = revision is null ? null : Number(revision);
        RetentionPolicyVersion version = snapshot.Policies
                                             .Where(item =>
                                                 item.Id == id && (expected is null || item.Revision.Value == expected))
                                             .OrderByDescending(static item => item.Revision.Value).FirstOrDefault() ??
                                         throw new KeyNotFoundException("Policy revision is absent.");
        return Write(new(1, version), WorkspaceRetentionJson.Default.PolicyProjection);
    }

    private static int ListHolds(WorkspaceCatalog catalog, string workspace, bool pins, CancellationToken ct)
    {
        WorkspaceRetentionSnapshot snapshot = catalog.InspectRetention(Workspace(workspace), ct);
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        return Write(
            new(1, now,
            [
                .. (pins ? snapshot.Pins : snapshot.Leases).Select(hold =>
                    new RetentionLeaseObservation(hold, hold.ExpirationAt(now)))
            ]),
            WorkspaceRetentionJson.Default.HoldListProjection);
    }

    private static int InspectHold(RetentionObligation hold)
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        return Write(new(1, now, new(hold, hold.ExpirationAt(now))), WorkspaceRetentionJson.Default.HoldProjection);
    }

    private static async Task<int> ReplyAsync(Task<RetentionMutationReceipt> pending)
    {
        RetentionMutationReceipt receipt = await pending;
        _ = Write(new(1, receipt), WorkspaceRetentionJson.Default.MutationProjection);
        return receipt.State is RetentionObligationState.Unresolved or RetentionObligationState.EnforcementPending
            or RetentionObligationState.ReleaseRequested
            ? 1
            : 0;
    }

    private static int Write<T>(T value, JsonTypeInfo<T> type)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, type));
        return 0;
    }

    private static Guid Id(string value) => WorkspaceIdentity.Parse(value);
    private static WorkspaceId Workspace(string id) => new(Id(id));
    private static RetentionMutationId Mutation(string id) => new(Id(id));
    private static long Number(string value) => long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    private static TimeSpan Duration(string value) => TimeSpan.ParseExact(value, "c", CultureInfo.InvariantCulture);
    private static RetentionScope Scope(string id, string revision) => new(Workspace(id), new(Number(revision)));

    private static RetentionSubject Subject(string domain, string kind, string target) =>
        new(new(new(Id(domain)), WorkspaceGraphCommand.ParseKind(kind), target));

    private static RetentionHoldChange Change(string workspace, string workspaceRevision, string operation,
        string owner, string revision) =>
        new(Scope(workspace, workspaceRevision), Mutation(operation), new(Id(owner)), Number(revision));
}

internal sealed record PolicySpecification(string Reason, ImmutableArray<RetentionRule> Rules);

internal sealed record PlanProjection(int SchemaVersion, string Path, string Sha256);

internal sealed record MigrateProjection(int CatalogSchemaVersion);

internal sealed record PolicyListProjection(int SchemaVersion, ImmutableArray<RetentionPolicyVersion> Policies);

internal sealed record PolicyProjection(int SchemaVersion, RetentionPolicyVersion Policy);

internal sealed record HoldListProjection(
    int SchemaVersion,
    DateTimeOffset EvaluatedUtc,
    ImmutableArray<RetentionLeaseObservation> Holds);

internal sealed record HoldProjection(int SchemaVersion, DateTimeOffset EvaluatedUtc, RetentionLeaseObservation Hold);

internal sealed record MutationProjection(int SchemaVersion, RetentionMutationReceipt Receipt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(PolicySpecification))]
[JsonSerializable(typeof(PlanProjection))]
[JsonSerializable(typeof(MigrateProjection))]
[JsonSerializable(typeof(PolicyListProjection))]
[JsonSerializable(typeof(PolicyProjection))]
[JsonSerializable(typeof(HoldListProjection))]
[JsonSerializable(typeof(HoldProjection))]
[JsonSerializable(typeof(MutationProjection))]
internal sealed partial class WorkspaceRetentionJson : JsonSerializerContext;