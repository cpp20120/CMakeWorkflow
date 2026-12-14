using System.Collections.Immutable;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using Wire = Capnp.Generated.WorkspaceRetention;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

internal static class WorkspaceRetentionWire
{
    internal const int MaximumBytes = 256 * 1024;

    private static readonly MessageLimits Limits = MessageLimits.Default with
    {
        MaxMessageBytes = MaximumBytes - 8,
        MaxSegmentBytes = MaximumBytes - 8,
        MaxBuilderBytes = MaximumBytes - 8,
        MaxListElements = 512,
        MaxTextBytes = 4096,
        MaxSegments = 1
    };

    internal static byte[] Encode(RetentionIntent intent)
    {
        Validate(intent);
        MessageBuilder message = new(Limits);
        Wire.RetentionMutation.Builder root = Wire.RetentionMutation.InitRoot(message);
        root.SetVersion(1);
        root.SetAction((ushort)intent.Kind);
        root.SetCatalog(WorkspaceIdentity.Encode(intent.Catalog));
        root.SetWorkspace(WorkspaceIdentity.Encode(intent.Scope.Workspace.Value));
        root.SetOperation(WorkspaceIdentity.Encode(intent.Operation.Value));
        root.SetSubjectId(WorkspaceIdentity.Encode(intent.Id));
        root.SetWorkspaceRevision(intent.Scope.ExpectedRevision.Value);
        root.SetExpectedRevision(intent.ExpectedRevision);
        root.SetExpectedActive(intent.ExpectedActive);
        if (intent.Owner is { } owner)
        {
            root.SetOwner(WorkspaceIdentity.Encode(owner.Value));
        }

        if (intent.Subject is { } subject)
        {
            Write(root.InitTarget(), subject.Resource);
            if (subject.ExecutionBinding is { } binding)
            {
                Write(root.InitBinding(), binding);
            }
        }

        if (intent.Reason is { } reason)
        {
            root.SetReason(reason);
        }

        root.SetDuration(intent.Duration?.Ticks ?? 0);
        if (!intent.Rules.IsDefaultOrEmpty)
        {
            RetentionRule[] rules =
            [
                .. intent.Rules.OrderBy(static rule => rule.Family)
                    .ThenBy(static rule => rule.Target?.Domain.Value).ThenBy(static rule => rule.Target?.Kind)
                    .ThenBy(static rule => rule.Target?.NativeId, StringComparer.Ordinal)
            ];
            Wire.RetentionMutation.RulesListBuilder list = root.InitRules(rules.Length);
            for (int i = 0; i < rules.Length; i++)
            {
                RetentionRule rule = rules[i];
                list[i].SetFamily((ushort)rule.Family);
                list[i].SetMode((ushort)rule.Mode);
                list[i].SetDuration(rule.Duration?.Ticks ?? 0);
                if (rule.Target is { } target)
                {
                    Write(list[i].InitTarget(), target);
                }
            }
        }

        return Finish(message);
    }

    internal static RetentionIntent ReadIntent(ReadOnlySpan<byte> bytes)
    {
        Wire.RetentionMutation.Reader root = Wire.RetentionMutation.ReadRoot(FrameCodec.Read(bytes, Limits));
        if (root.Version != 1 || root.Rules.Count > 256)
        {
            throw new InvalidDataException("Unsupported retention intent frame.");
        }

        ImmutableArray<RetentionRule>.Builder rules = ImmutableArray.CreateBuilder<RetentionRule>(root.Rules.Count);
        for (int i = 0; i < root.Rules.Count; i++)
        {
            Wire.Rule.Reader rule = root.Rules[i];
            rules.Add(new((RetentionFamily)rule.Family, (RetentionMode)rule.Mode,
                rule.HasTarget ? Read(rule.Target) : null,
                rule.Duration == 0 ? null : TimeSpan.FromTicks(rule.Duration)));
        }

        RetentionIntent intent = new(WorkspaceIdentity.Parse(root.DecodeCatalog()),
            new(new(WorkspaceIdentity.Parse(root.DecodeWorkspace())), new(root.WorkspaceRevision)),
            new(WorkspaceIdentity.Parse(root.DecodeOperation())), (RetentionMutationKind)root.Action,
            WorkspaceIdentity.Parse(root.DecodeSubjectId()),
            root.ExpectedRevision, root.ExpectedActive,
            root.DecodeOwner() is { } owner ? new(WorkspaceIdentity.Parse(owner)) : null,
            root.HasTarget ? new(Read(root.Target), root.HasBinding ? Read(root.Binding) : null) : null,
            root.DecodeReason(),
            root.Duration == 0 ? null : TimeSpan.FromTicks(root.Duration), rules.MoveToImmutable());
        return bytes.SequenceEqual(Encode(intent))
            ? intent
            : throw new InvalidDataException("Retention intent is not canonical.");
    }

    internal static byte[] EncodeReceipt(string intent, RetentionReceiptData data)
    {
        MessageBuilder message = new(Limits);
        Wire.RetentionReceipt.Builder root = Wire.RetentionReceipt.InitRoot(message);
        root.SetVersion(1);
        root.SetIntent(WorkspaceIdentity.RequireDigest(intent));
        root.SetStatus((ushort)data.State);
        root.SetRevision(WorkspaceIdentity.Revision(data.Revision));
        root.SetActiveRevision(data.ActiveRevision);
        root.SetAcquired(WorkspaceIdentity.Encode(data.Acquisition.Value));
        root.SetCreated(data.Created.UtcTicks);
        root.SetObserved(data.Observed.UtcTicks);
        root.SetExpires(data.Expires?.UtcTicks ?? 0);
        root.SetDetail(WorkspaceIdentity.RequireText(data.Detail, 512));
        return Finish(message);
    }

    internal static RetentionReceiptData ReadReceipt(ReadOnlySpan<byte> bytes, string intent)
    {
        Wire.RetentionReceipt.Reader root = Wire.RetentionReceipt.ReadRoot(FrameCodec.Read(bytes, Limits));
        RetentionReceiptData data = new((RetentionObligationState)root.Status, root.Revision, root.ActiveRevision,
            new(WorkspaceIdentity.Parse(root.DecodeAcquired())), new(root.Created, TimeSpan.Zero),
            new(root.Observed, TimeSpan.Zero),
            root.Expires == 0 ? null : new DateTimeOffset(root.Expires, TimeSpan.Zero),
            WorkspaceIdentity.RequireText(root.DecodeDetail(), 512));
        return root.Version == 1 && root.DecodeIntent() == intent && data.State != RetentionObligationState.None &&
               Enum.IsDefined(data.State) && bytes.SequenceEqual(EncodeReceipt(intent, data))
            ? data
            : throw new InvalidDataException("Retention receipt does not match canonical authority evidence.");
    }

    private static void Validate(RetentionIntent intent)
    {
        _ = WorkspaceIdentity.Revision(intent.Scope.ExpectedRevision.Value);
        if (intent.Kind == RetentionMutationKind.None || !Enum.IsDefined(intent.Kind) ||
            intent.ExpectedRevision < 0 || intent.ExpectedActive < 0 ||
            intent.Rules is { IsDefault: false, Length: > 256 })
        {
            throw new ArgumentException("Invalid retention mutation shape.", nameof(intent));
        }

        bool publish = intent.Kind == RetentionMutationKind.PublishPolicy;
        bool policy = publish || intent.Kind == RetentionMutationKind.ActivatePolicy;
        bool create = intent.Kind is RetentionMutationKind.AddPin or RetentionMutationKind.AcquireLease;
        bool limited = intent.Kind is RetentionMutationKind.AcquireLease or RetentionMutationKind.RenewLease;
        if (publish == intent.Rules.IsDefaultOrEmpty || (intent.Subject is not null) != create ||
            (intent.Owner is not null) == policy ||
            (intent.Reason is not null) != (publish || create) || (intent.Duration is not null) != limited ||
            (!create && !publish && intent.ExpectedRevision == 0))
        {
            throw new ArgumentException("Retention mutation fields do not match the action.", nameof(intent));
        }

        if (intent.Reason is { } reason)
        {
            _ = WorkspaceIdentity.RequireText(reason, 256);
        }

        if (intent.Duration is { } duration)
        {
            ValidateDuration(duration);
        }

        if (publish)
        {
            HashSet<(RetentionFamily, ResourceIdentity?)> keys = [];
            foreach (RetentionRule rule in intent.Rules)
            {
                if (!Enum.IsDefined(rule.Family) || rule.Mode == RetentionMode.None || !Enum.IsDefined(rule.Mode) ||
                    (rule.Target is not null && rule.Family == RetentionFamily.None) ||
                    (rule.Duration is not null) != (rule.Mode == RetentionMode.Duration) ||
                    !keys.Add((rule.Family, rule.Target)))
                {
                    throw new ArgumentException("Invalid or duplicate retention rule.", nameof(intent));
                }

                if (rule.Duration is { } interval)
                {
                    ValidateDuration(interval);
                }
            }
        }
    }

    private static void ValidateDuration(TimeSpan time)
    {
        if (time <= TimeSpan.Zero || time > TimeSpan.FromDays(3650))
        {
            throw new ArgumentOutOfRangeException(nameof(time),
                "Retention durations must be positive and at most 3650 days.");
        }
    }

    private static void Write(Wire.Resource.Builder builder, ResourceIdentity identity)
    {
        ResourceGraphResolver.RequireIdentity(identity.Kind, identity.NativeId);
        builder.SetDomain(WorkspaceIdentity.Encode(identity.Domain.Value));
        builder.SetKind((ushort)identity.Kind);
        builder.SetIdentity(identity.NativeId);
    }

    private static ResourceIdentity Read(Wire.Resource.Reader reader) =>
        new(new(WorkspaceIdentity.Parse(reader.DecodeDomain())), (ResourceKind)reader.Kind,
            WorkspaceIdentity.RequireText(reader.DecodeIdentity()));

    private static byte[] Finish(MessageBuilder message) =>
        CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
}