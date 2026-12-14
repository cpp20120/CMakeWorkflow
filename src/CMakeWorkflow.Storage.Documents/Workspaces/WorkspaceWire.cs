using System.Collections.Immutable;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.WorkspaceAuthority;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

internal static class WorkspaceWire
{
    internal const int MaximumBytes = 256 * 1024;

    private static readonly MessageLimits Limits = MessageLimits.Default with
    {
        MaxMessageBytes = MaximumBytes - 8,
        MaxSegmentBytes = MaximumBytes - 8,
        MaxBuilderBytes = MaximumBytes - 8,
        MaxListElements = 16_384,
        MaxTextBytes = 16_384,
        MaxSegments = 1
    };

    internal static byte[] Encode(WorkspaceDescriptor descriptor)
    {
        MessageBuilder message = new(Limits);
        Wire.Descriptor.Builder value = Start(message, 1).InitDescriptor();
        value.SetId(WorkspaceIdentity.Encode(descriptor.Id.Value));
        value.SetTenant(WorkspaceIdentity.Encode(descriptor.Tenant.Value));
        value.SetOwner(WorkspaceIdentity.Encode(descriptor.Owner.Value));
        value.SetName(WorkspaceIdentity.RequireText(descriptor.Name, 256));
        value.SetRevision(WorkspaceIdentity.Revision(descriptor.Revision.Value));
        return Finish(message);
    }

    internal static byte[] Encode(WorkspaceAdoptionPlan plan)
    {
        MessageBuilder message = new(Limits);
        Wire.Adoption.Builder value = Start(message, 2).InitAdoption();
        value.SetOperation(WorkspaceIdentity.Encode(plan.Operation));
        value.SetWorkspace(WorkspaceIdentity.Encode(plan.Workspace.Value));
        value.SetRevision(WorkspaceIdentity.Revision(plan.ExpectedRevision.Value));
        value.SetCatalog(WorkspaceIdentity.Encode(plan.Catalog));
        value.SetDeployment(plan.Deployment);
        value.SetLegacyId(plan.LegacyId);
        value.SetEpoch(plan.Epoch);
        value.SetFingerprint(plan.Fingerprint);
        Wire.Adoption.BindingsListBuilder list = value.InitBindings(plan.Bindings.Length);
        for (int i = 0; i < list.Count; i++)
        {
            AdoptionBinding binding = plan.Bindings[i];
            list[i].SetId(WorkspaceIdentity.Encode(binding.Id.Value));
            list[i].SetDomain(WorkspaceIdentity.Encode(binding.Domain.Value));
            list[i].SetKind((ushort)binding.Kind);
            list[i].SetLocation(binding.Location);
            list[i].SetSchema(binding.Schema);
            list[i].SetCapabilities((ushort)binding.Capabilities);
        }

        return Finish(message);
    }

    internal static byte[] Encode(WorkspaceMutationReceipt receipt)
    {
        MessageBuilder message = new(Limits);
        Wire.Receipt.Builder value = Start(message, 3).InitReceipt();
        value.SetOperation(WorkspaceIdentity.Encode(receipt.Operation));
        value.SetWorkspace(WorkspaceIdentity.Encode(receipt.Workspace.Value));
        value.SetRevision(WorkspaceIdentity.Revision(receipt.Revision.Value));
        value.SetIntent(WorkspaceIdentity.RequireDigest(receipt.IntentSha256));
        value.SetDescriptor(receipt.DescriptorDocument.Value);
        if (receipt.PlanDocument is { } plan)
        {
            value.SetPlan(plan.Value);
        }

        value.SetKind((ushort)receipt.Kind);
        return Finish(message);
    }

    internal static object Decode(ReadOnlySpan<byte> bytes)
    {
        Wire.WorkspaceEvidence.Reader root = Wire.WorkspaceEvidence.ReadRoot(FrameCodec.Read(bytes, Limits));
        if (root.Version != 1)
        {
            throw new InvalidDataException("Unknown Workspace evidence version.");
        }

        (object Value, byte[] Canonical) decoded = root.Kind switch
        {
            1 => Canonical(ReadDescriptor(root.Descriptor), Encode),
            2 => Canonical(ReadPlan(root.Adoption), Encode),
            3 => Canonical(ReadReceipt(root.Receipt), Encode),
            _ => throw new InvalidDataException("Unknown Workspace evidence kind.")
        };
        return bytes.SequenceEqual(decoded.Canonical)
            ? decoded.Value
            : throw new InvalidDataException("Workspace evidence frame is not canonical.");
    }

    private static (object, byte[]) Canonical<T>(T value, Func<T, byte[]> encode) where T : class =>
        (value, encode(value));

    private static Wire.WorkspaceEvidence.Builder Start(MessageBuilder message, ushort kind)
    {
        Wire.WorkspaceEvidence.Builder root = Wire.WorkspaceEvidence.InitRoot(message);
        root.SetVersion(1);
        root.SetKind(kind);
        return root;
    }

    private static byte[] Finish(MessageBuilder message) =>
        CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));

    private static WorkspaceDescriptor ReadDescriptor(Wire.Descriptor.Reader value) => new(
        new(WorkspaceIdentity.Parse(value.DecodeId())), new(WorkspaceIdentity.Parse(value.DecodeTenant())),
        new(WorkspaceIdentity.Parse(value.DecodeOwner())), WorkspaceIdentity.RequireText(value.DecodeName(), 256),
        new(WorkspaceIdentity.Revision(value.Revision)));

    private static WorkspaceAdoptionPlan ReadPlan(Wire.Adoption.Reader value)
    {
        string deployment = WorkspaceIdentity.RequireText(value.DecodeDeployment());
        string legacy = WorkspaceIdentity.RequireText(value.DecodeLegacyId(), 32);
        if (value.Epoch is < 9 or > 13 || !Path.IsPathFullyQualified(deployment) ||
            legacy.Length != 32 || !Guid.TryParseExact(legacy, "N", out _) || value.Bindings.Count is < 1 or > 32)
        {
            throw new InvalidDataException("Invalid Workspace adoption deployment.");
        }

        ImmutableArray<AdoptionBinding>.Builder bindings =
            ImmutableArray.CreateBuilder<AdoptionBinding>(value.Bindings.Count);
        foreach (Wire.Binding.Reader binding in value.Bindings)
        {
            string path = WorkspaceIdentity.RequireText(binding.DecodeLocation());
            if (!Enum.IsDefined((WorkspaceStorageKind)binding.Kind) || !Path.IsPathFullyQualified(path))
            {
                throw new InvalidDataException("Invalid Workspace adoption binding.");
            }

            bindings.Add(new(new(WorkspaceIdentity.Parse(binding.DecodeId())),
                new(WorkspaceIdentity.Parse(binding.DecodeDomain())),
                (WorkspaceStorageKind)binding.Kind, path, WorkspaceIdentity.RequireText(binding.DecodeSchema(), 128),
                (WorkspaceStorageCapabilities)binding.Capabilities));
        }

        return new(WorkspaceIdentity.Parse(value.DecodeOperation()),
            new(WorkspaceIdentity.Parse(value.DecodeWorkspace())),
            new(WorkspaceIdentity.Revision(value.Revision)), WorkspaceIdentity.Parse(value.DecodeCatalog()), deployment,
            legacy, value.Epoch,
            WorkspaceIdentity.RequireDigest(value.DecodeFingerprint()), bindings.MoveToImmutable());
    }

    private static WorkspaceMutationReceipt ReadReceipt(Wire.Receipt.Reader value)
    {
        WorkspaceMutationKind kind = (WorkspaceMutationKind)value.Kind;
        string? plan = value.DecodePlan();
        return kind == WorkspaceMutationKind.None || !Enum.IsDefined(kind) ||
               kind == WorkspaceMutationKind.Adopt != (plan is not null)
            ? throw new InvalidDataException("Invalid Workspace mutation receipt.")
            : new(WorkspaceIdentity.Parse(value.DecodeOperation()),
                new(WorkspaceIdentity.Parse(value.DecodeWorkspace())),
                new(WorkspaceIdentity.Revision(value.Revision)), WorkspaceIdentity.RequireDigest(value.DecodeIntent()),
                new DocumentId(WorkspaceIdentity.RequireDigest(value.DecodeDescriptor())),
                plan is not null ? new DocumentId(WorkspaceIdentity.RequireDigest(plan)) : null, kind);
    }
}