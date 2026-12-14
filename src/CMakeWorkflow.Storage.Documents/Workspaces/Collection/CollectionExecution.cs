using System.Collections.Immutable;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.WorkspaceCollectionExecution;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public readonly record struct CollectionExecutionId(Guid Value);

public sealed record CollectionExecutionRequest(
    CollectionExecutionId Id,
    string PlanSha256,
    CollectionReceipt Approval);

public enum CollectionExecutionState
{
    None,
    Admitted,
    Executing,
    Blocked,
    Cancelled,
    Completed,
    Abandoning,
    Abandoned
}

public enum CollectionUnitProgress
{
    Pending = 0,
    IntentCommitted,
    DescriptorsPruned
}

public sealed record CollectionUnitReceipt(int Position, string EffectSha256, CollectionUnit Unit);

public sealed record CollectionExecutionReceipt(
    CollectionExecutionId Id,
    Guid Catalog,
    string PlanSha256,
    CollectionReceipt Approval,
    CollectionScope Scope,
    CollectionExecutionState State,
    int CompletedUnits,
    int TotalUnits,
    int RemovedDescriptors,
    long RemovedBlobFileBytes,
    CollectionUnitProgress CurrentUnit,
    string? Detail,
    string ReceiptSha256)
{
    public int PendingUnits => TotalUnits - CompletedUnits;

    public bool RecoveryRequired =>
        State is not (CollectionExecutionState.Completed or CollectionExecutionState.Abandoned);
}

internal sealed record CollectionUnitProof(string Descriptors, string Blob);

internal sealed record CollectionExecutionProof(string UnchangedGraph, ImmutableArray<CollectionUnitProof> Units);

internal sealed record CollectionExecutionIntent(CollectionExecutionRequest Request, CollectionExecutionProof Proof);

internal sealed record CollectionExecutionProgress(
    int Position,
    CollectionUnitProgress Phase,
    CollectionExecutionState State,
    string? Detail = null)
{
    internal bool CanTransitionTo(CollectionExecutionProgress next, int units)
    {
        if (State is CollectionExecutionState.Completed or CollectionExecutionState.Abandoned || next.Position > units)
        {
            return false;
        }

        bool unchanged = next.Position == Position && next.Phase == Phase;
        return next.State switch
        {
            CollectionExecutionState.Executing when State != CollectionExecutionState.Abandoning => (Phase, next.Phase)
                switch
            {
                (CollectionUnitProgress.Pending, CollectionUnitProgress.IntentCommitted) =>
                    next.Position == Position && Position < units,
                (CollectionUnitProgress.IntentCommitted, CollectionUnitProgress.DescriptorsPruned) =>
                    next.Position == Position,
                (CollectionUnitProgress.DescriptorsPruned, CollectionUnitProgress.Pending) => next.Position ==
                    Position + 1,
                _ => false
            },
            CollectionExecutionState.Completed => State != CollectionExecutionState.Abandoning && unchanged &&
                                                  Position == units,
            CollectionExecutionState.Cancelled or CollectionExecutionState.Blocked
                or CollectionExecutionState.Abandoning =>
                State != CollectionExecutionState.Abandoning && unchanged,
            CollectionExecutionState.Abandoned => State == CollectionExecutionState.Abandoning && unchanged,
            CollectionExecutionState.None or CollectionExecutionState.Admitted
                or CollectionExecutionState.Executing => false,
            _ => false
        };
    }
}

internal sealed record CollectionExecutionRecord(
    CollectionExecutionIntent Intent,
    string IntentSha256,
    CollectionExecutionProgress Progress,
    string ProgressSha256,
    CollectionPlan Plan)
{
    internal CollectionExecutionReceipt Receipt => new(Intent.Request.Id, Plan.Catalog, Intent.Request.PlanSha256,
        Intent.Request.Approval,
        Plan.Scope, Progress.State, Progress.Position, Plan.Effects.Length,
        Plan.Effects.Take(Progress.Position).Sum(static effect => effect.Unit.Descriptors.Length),
        Plan.Effects.Take(Progress.Position).Sum(static effect => effect.Unit.ByteLength), Progress.Phase,
        Progress.Detail, ProgressSha256);
}

internal static class CollectionExecutionWire
{
    internal const int MaximumIntentBytes = 2 * 1024 * 1024;

    private static readonly MessageLimits Limits = MessageLimits.Default with
    {
        MaxMessageBytes = MaximumIntentBytes - 8,
        MaxSegmentBytes = MaximumIntentBytes - 8,
        MaxBuilderBytes = MaximumIntentBytes - 8,
        MaxListElements = CollectionPlan.MaximumCandidates,
        MaxTextBytes = 1024,
        MaxSegments = 1
    };

    internal static byte[] Encode(CollectionExecutionIntent intent)
    {
        CollectionExecutionRequest request = intent.Request;
        CollectionReceipt approval = request.Approval;
        MessageBuilder message = new(Limits);
        Wire.ExecutionIntent.Builder root = Wire.ExecutionIntent.InitRoot(message);
        root.SetVersion(1);
        root.SetCapability(CollectionPlanner.Capability);
        root.SetOperation(WorkspaceIdentity.Encode(request.Id.Value));
        root.SetCatalog(WorkspaceIdentity.Encode(approval.Catalog));
        root.SetPlan(WorkspaceIdentity.RequireDigest(request.PlanSha256));
        root.SetApproval(WorkspaceIdentity.RequireDigest(approval.ReceiptSha256));
        root.SetApprovalOperation(WorkspaceIdentity.Encode(approval.Operation));
        root.SetPrincipal(WorkspaceIdentity.Encode(approval.Principal?.Value ?? Guid.Empty));
        root.SetUnchangedGraph(WorkspaceIdentity.RequireDigest(intent.Proof.UnchangedGraph));
        Wire.ExecutionIntent.UnitsListBuilder units = root.InitUnits(intent.Proof.Units.Length);
        for (int i = 0; i < units.Count; i++)
        {
            units[i].SetDescriptors(WorkspaceIdentity.RequireDigest(intent.Proof.Units[i].Descriptors));
            units[i].SetBlob(WorkspaceIdentity.RequireDigest(intent.Proof.Units[i].Blob));
        }

        return Finish(message);
    }

    internal static CollectionExecutionIntent DecodeIntent(ReadOnlySpan<byte> bytes)
    {
        Wire.ExecutionIntent.Reader root = Wire.ExecutionIntent.ReadRoot(FrameCodec.Read(bytes, Limits));
        if (root.Version != 1 || root.DecodeCapability() != CollectionPlanner.Capability ||
            root.Units.Count > CollectionPlan.MaximumCandidates)
        {
            throw new InvalidDataException("Unsupported collection execution intent.");
        }

        string plan = WorkspaceIdentity.RequireDigest(root.DecodePlan());
        ImmutableArray<CollectionUnitProof>.Builder units =
            ImmutableArray.CreateBuilder<CollectionUnitProof>(root.Units.Count);
        for (int i = 0; i < root.Units.Count; i++)
        {
            units.Add(new(WorkspaceIdentity.RequireDigest(root.Units[i].DecodeDescriptors()),
                WorkspaceIdentity.RequireDigest(root.Units[i].DecodeBlob())));
        }

        CollectionExecutionIntent result = new(new(new(WorkspaceIdentity.Parse(root.DecodeOperation())), plan,
                new(WorkspaceIdentity.Parse(root.DecodeApprovalOperation()), plan,
                    WorkspaceIdentity.Parse(root.DecodeCatalog()),
                    new(WorkspaceIdentity.Parse(root.DecodePrincipal())),
                    WorkspaceIdentity.RequireDigest(root.DecodeApproval()))),
            new(WorkspaceIdentity.RequireDigest(root.DecodeUnchangedGraph()), units.MoveToImmutable()));
        return bytes.SequenceEqual(Encode(result))
            ? result
            : throw new InvalidDataException("Collection execution intent is not canonical.");
    }

    internal static byte[] Encode(string intent, CollectionExecutionProgress progress)
    {
        MessageBuilder message = new(Limits);
        Wire.ExecutionProgress.Builder root = Wire.ExecutionProgress.InitRoot(message);
        root.SetVersion(1);
        root.SetIntent(WorkspaceIdentity.RequireDigest(intent));
        root.SetPosition(progress.Position);
        root.SetPhase((ushort)progress.Phase);
        root.SetStatus((ushort)progress.State);
        if (progress.Detail is { } detail)
        {
            root.SetDetail(WorkspaceIdentity.RequireText(detail, 512));
        }

        return Finish(message);
    }

    internal static CollectionExecutionProgress DecodeProgress(ReadOnlySpan<byte> bytes, string intent, int total)
    {
        Wire.ExecutionProgress.Reader root = Wire.ExecutionProgress.ReadRoot(FrameCodec.Read(bytes, Limits));
        CollectionExecutionProgress result = new(root.Position, (CollectionUnitProgress)root.Phase,
            (CollectionExecutionState)root.Status, root.DecodeDetail());
        bool valid = root.Version == 1 && root.DecodeIntent() == intent && result.Position >= 0 &&
                     result.Position <= total &&
                     result.State != CollectionExecutionState.None && Enum.IsDefined(result.State) &&
                     Enum.IsDefined(result.Phase) &&
                     (result.Position != total || result.Phase == CollectionUnitProgress.Pending) &&
                     (result.State != CollectionExecutionState.Completed || result.Position == total) &&
                     bytes.SequenceEqual(Encode(intent, result));
        return valid
            ? result
            : throw new InvalidDataException(
                "Collection execution progress does not match canonical authority evidence.");
    }

    private static byte[] Finish(MessageBuilder message) =>
        CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
}