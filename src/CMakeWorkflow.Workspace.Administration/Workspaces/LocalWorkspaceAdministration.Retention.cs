using System.Collections.Immutable;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Developer.Workspaces;

public sealed partial class LocalWorkspaceAdministration
{
    /// <summary>Publishes the exact canonical policy plan without activating or applying it.</summary>
    public async Task<RetentionPlanArtifact> PlanRetentionPolicyAsync(RetentionPolicyChange change, string destination,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        ct.ThrowIfCancellationRequested();
        byte[] frame = Catalog.PlanRetentionPolicy(change);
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

        return new(path, WorkspaceIdentity.Digest(frame));
    }

    /// <summary>Applies an explicitly reviewed plan; the native authority verifies its digest and mutation identity.</summary>
    public async Task<RetentionMutationReceipt> ApplyRetentionPolicyAsync(string plan, string sha256,
        CancellationToken ct = default)
    {
        await using FileStream stream = new(WorkspaceStorageProbe.Canonical(plan), FileMode.Open, FileAccess.Read,
            FileShare.Read);
        const int maximum = 256 * 1024;
        if (stream.Length is < 1 or > maximum)
        {
            throw new InvalidDataException("Retention input exceeds the approved frame budget or is empty.");
        }

        byte[] bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, ct);
        return await Catalog.ApplyRetentionPolicyAsync(bytes, sha256, ct);
    }

    /// <summary>Returns the exact revision, or the latest published revision when omitted.</summary>
    public RetentionPolicyVersion GetRetentionPolicy(WorkspaceId workspace, RetentionPolicyId policy,
        RetentionPolicyRevision? revision = null, CancellationToken ct = default) =>
        Catalog.InspectRetention(workspace, ct).Policies
            .Where(item => item.Id == policy && (revision is null || item.Revision == revision.Value))
            .OrderByDescending(static item => item.Revision.Value).FirstOrDefault() ??
        throw new KeyNotFoundException("Policy revision is absent.");

    /// <summary>Observes pin expiration at one explicit clock instant, without changing native holds.</summary>
    public RetentionHoldInventory ListRetentionPins(WorkspaceId workspace, TimeProvider? clock = null,
        CancellationToken ct = default)
    {
        WorkspaceRetentionSnapshot snapshot = Catalog.InspectRetention(workspace, ct);
        return ObserveHolds(snapshot.Pins, clock);
    }

    /// <summary>Observes lease expiration at one explicit clock instant, without changing native holds.</summary>
    public RetentionHoldInventory ListRetentionLeases(WorkspaceId workspace, TimeProvider? clock = null,
        CancellationToken ct = default)
    {
        WorkspaceRetentionSnapshot snapshot = Catalog.InspectRetention(workspace, ct);
        return ObserveHolds(snapshot.Leases, clock);
    }

    public RetentionHoldEvaluation GetRetentionPin(WorkspaceId workspace, RetentionPinId pin, TimeProvider? clock = null) =>
        ObserveHold(Catalog.InspectRetentionPin(workspace, pin), clock);

    public RetentionHoldEvaluation GetRetentionLease(WorkspaceId workspace, RetentionLeaseId lease, TimeProvider? clock = null) =>
        ObserveHold(Catalog.InspectRetentionLease(workspace, lease), clock);

    private static RetentionHoldInventory ObserveHolds(ImmutableArray<RetentionObligation> holds, TimeProvider? clock)
    {
        DateTimeOffset now = (clock ?? TimeProvider.System).GetUtcNow();
        return new(now, [.. holds.Select(hold => new RetentionLeaseObservation(hold, hold.ExpirationAt(now)))]);
    }

    private static RetentionHoldEvaluation ObserveHold(RetentionObligation hold, TimeProvider? clock)
    {
        DateTimeOffset now = (clock ?? TimeProvider.System).GetUtcNow();
        return new(now, new(hold, hold.ExpirationAt(now)));
    }
}

public sealed record RetentionPlanArtifact(string Path, string Sha256);

public sealed record RetentionHoldInventory(DateTimeOffset EvaluatedUtc, ImmutableArray<RetentionLeaseObservation> Holds);

public sealed record RetentionHoldEvaluation(DateTimeOffset EvaluatedUtc, RetentionLeaseObservation Hold);
