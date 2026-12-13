using System.Collections.Immutable;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using Wire = Capnp.Generated.WorkspaceCollection;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public sealed record CollectionWorkspaceRevision(WorkspaceId Id, WorkspaceRevision Revision);

public sealed record CollectionPlanBinding(
    Guid Id,
    WorkspaceId Workspace,
    StorageDomainId Domain,
    WorkspaceStorageKind Kind,
    string NativeSchema,
    string Location,
    bool Excluded);

public sealed record CollectionPlan(
    Guid Catalog,
    CollectionScope Scope,
    ImmutableArray<CollectionWorkspaceRevision> Workspaces,
    string GraphSha256,
    string RetentionSha256,
    string EvaluationSha256,
    DateTimeOffset EvaluatedUtc,
    string CandidateSha256,
    ResourceGraphOptions Budget,
    int MaxCandidates,
    ImmutableArray<CollectionEffect> Effects,
    ImmutableArray<CollectionPlanBinding> Bindings)
{
    public const int MaximumBytes = 16 * 1024 * 1024;
    public const int MaximumCandidates = 10_000;

    public long EstimatedBytes => Effects.Sum(static effect => effect.Unit.ByteLength);

    public byte[] Encode()
    {
        Validate();
        MessageBuilder message = new(Limits);
        Wire.CollectionPlan.Builder plan = Wire.CollectionPlan.InitRoot(message);
        plan.SetVersion(1);
        plan.SetCapability(CollectionPlanner.Capability);
        plan.SetCatalog(WorkspaceIdentity.Encode(Catalog));
        plan.SetGraph(GraphSha256);
        plan.SetRetention(RetentionSha256);
        plan.SetEvaluation(EvaluationSha256);
        plan.SetEvaluatedTicks(EvaluatedUtc.UtcTicks);
        plan.SetNativeInventory(CandidateSha256);
        if (Scope.Domain is { } domain)
        {
            plan.SetDomain(WorkspaceIdentity.Encode(domain.Value));
        }

        plan.SetFamily((ushort)(Scope.Family ?? ResourceKind.None));
        plan.SetResources(Budget.MaxResources);
        plan.SetReferences(Budget.MaxReferences);
        plan.SetReadBytes(Budget.MaxReadBytes);
        plan.SetCandidates(MaxCandidates);
        Wire.CollectionPlan.WorkspacesListBuilder workspaces = plan.InitWorkspaces(Workspaces.Length);
        for (int i = 0; i < workspaces.Count; i++)
        {
            workspaces[i].SetId(WorkspaceIdentity.Encode(Workspaces[i].Id.Value));
            workspaces[i].SetRevision(Workspaces[i].Revision.Value);
        }

        Wire.CollectionPlan.BindingsListBuilder bindings = plan.InitBindings(Bindings.Length);
        for (int i = 0; i < bindings.Count; i++)
        {
            CollectionPlanBinding binding = Bindings[i];
            bindings[i].SetId(WorkspaceIdentity.Encode(binding.Id));
            bindings[i].SetWorkspace(WorkspaceIdentity.Encode(binding.Workspace.Value));
            bindings[i].SetDomain(WorkspaceIdentity.Encode(binding.Domain.Value));
            bindings[i].SetKind((ushort)binding.Kind);
            bindings[i].SetNativeSchema(binding.NativeSchema);
            bindings[i].SetLocation(binding.Location);
            bindings[i].SetExcluded(binding.Excluded);
        }

        plan.SetEstimatedBytes(EstimatedBytes);
        Wire.CollectionPlan.EffectsListBuilder effects = plan.InitEffects(Effects.Length);
        for (int i = 0; i < effects.Count; i++)
        {
            CollectionEffect effect = Effects[i];
            effects[i].SetDomain(WorkspaceIdentity.Encode(effect.Unit.Blob.Domain.Value));
            effects[i].SetBlob(effect.Unit.Blob.NativeId);
            effects[i].SetBytes(effect.Unit.ByteLength);
            Wire.Effect.DocumentsListBuilder documents = effects[i].InitDocuments(effect.Unit.Descriptors.Length);
            for (int j = 0; j < documents.Count; j++)
            {
                documents.Set(j, effect.Unit.Descriptors[j].NativeId);
            }

            Wire.Effect.AfterListBuilder after = effects[i].InitAfter(effect.After.Length);
            for (int j = 0; j < after.Count; j++)
            {
                after.Set(j, WorkspaceIdentity.Encode(effect.After[j].Domain.Value) + "/" + effect.After[j].NativeId);
            }
        }

        return Finish(message);
    }

    public static CollectionPlan Decode(ReadOnlySpan<byte> bytes)
    {
        Wire.CollectionPlan.Reader plan = Wire.CollectionPlan.ReadRoot(FrameCodec.Read(bytes, Limits));
        if (plan.Version != 1 || plan.DecodeCapability() != CollectionPlanner.Capability ||
            plan.Workspaces.Count is < 1 or > 128 ||
            plan.Candidates is < 1 or > MaximumCandidates || plan.Effects.Count > plan.Candidates ||
            plan.Bindings.Count is < 1 or > 2048 ||
            plan.EvaluatedTicks is < 1 or > 3155378975999999999L)
        {
            throw new InvalidDataException("Unsupported or unbounded collection plan.");
        }

        ImmutableArray<CollectionWorkspaceRevision>.Builder workspaces =
            ImmutableArray.CreateBuilder<CollectionWorkspaceRevision>(plan.Workspaces.Count);
        for (int i = 0; i < plan.Workspaces.Count; i++)
        {
            workspaces.Add(new(new(WorkspaceIdentity.Parse(plan.Workspaces[i].DecodeId())),
                new(plan.Workspaces[i].Revision)));
        }

        ImmutableArray<CollectionEffect>.Builder effects =
            ImmutableArray.CreateBuilder<CollectionEffect>(plan.Effects.Count);
        for (int i = 0; i < plan.Effects.Count; i++)
        {
            Wire.Effect.Reader effect = plan.Effects[i];
            StorageDomainId domain = new(WorkspaceIdentity.Parse(effect.DecodeDomain()));
            ImmutableArray<ResourceIdentity>.Builder documents =
                ImmutableArray.CreateBuilder<ResourceIdentity>(effect.Documents.Count);
            for (int j = 0; j < effect.Documents.Count; j++)
            {
                documents.Add(new(domain, ResourceKind.Document,
                    WorkspaceIdentity.RequireDigest(effect.Documents.Decode(j))));
            }

            ImmutableArray<ResourceIdentity>.Builder after =
                ImmutableArray.CreateBuilder<ResourceIdentity>(effect.After.Count);
            for (int j = 0; j < effect.After.Count; j++)
            {
                string key = effect.After.Decode(j) ?? string.Empty;
                if (key.Length != 101 || key[36] != '/')
                {
                    throw new InvalidDataException("Invalid collection dependency.");
                }

                after.Add(new(new(WorkspaceIdentity.Parse(key[..36])), ResourceKind.Blob,
                    WorkspaceIdentity.RequireDigest(key[37..])));
            }

            effects.Add(new(new(new(domain, ResourceKind.Blob, WorkspaceIdentity.RequireDigest(effect.DecodeBlob())),
                documents.MoveToImmutable(), effect.Bytes, false), after.MoveToImmutable()));
        }

        ImmutableArray<CollectionPlanBinding>.Builder bindings =
            ImmutableArray.CreateBuilder<CollectionPlanBinding>(plan.Bindings.Count);
        for (int i = 0; i < plan.Bindings.Count; i++)
        {
            Wire.Binding.Reader binding = plan.Bindings[i];
            bindings.Add(new(WorkspaceIdentity.Parse(binding.DecodeId()),
                new(WorkspaceIdentity.Parse(binding.DecodeWorkspace())),
                new(WorkspaceIdentity.Parse(binding.DecodeDomain())), (WorkspaceStorageKind)binding.Kind,
                WorkspaceIdentity.RequireText(binding.DecodeNativeSchema(), 128),
                WorkspaceIdentity.RequireText(binding.DecodeLocation()), binding.Excluded));
        }

        ImmutableArray<CollectionWorkspaceRevision> revisions = workspaces.MoveToImmutable();
        CollectionScope scope = new([.. revisions.Select(static item => item.Id)],
            plan.HasDomain ? new(WorkspaceIdentity.Parse(plan.DecodeDomain())) : null,
            plan.Family == 0 ? null : (ResourceKind)plan.Family);
        CollectionPlan decoded = new(WorkspaceIdentity.Parse(plan.DecodeCatalog()), scope, revisions,
            WorkspaceIdentity.RequireDigest(plan.DecodeGraph()),
            WorkspaceIdentity.RequireDigest(plan.DecodeRetention()),
            WorkspaceIdentity.RequireDigest(plan.DecodeEvaluation()), new(plan.EvaluatedTicks, TimeSpan.Zero),
            WorkspaceIdentity.RequireDigest(plan.DecodeNativeInventory()),
            new(plan.Resources, plan.References, MaxReadBytes: plan.ReadBytes),
            plan.Candidates, effects.MoveToImmutable(), bindings.MoveToImmutable());
        return bytes.SequenceEqual(decoded.Encode())
            ? decoded
            : throw new InvalidDataException("Collection plan is not canonical.");
    }

    private void Validate()
    {
        if (Workspaces.Length is < 1 or > 128 ||
            !Scope.Workspaces.SequenceEqual(Workspaces.Select(static item => item.Id)) ||
            !Workspaces.Select(static item => item.Id.Value)
                .SequenceEqual(Workspaces.Select(static item => item.Id.Value).Distinct().Order()) ||
            Workspaces.Any(static item => item.Revision.Value <= 0) ||
            Scope.Family is not (null or ResourceKind.Blob or ResourceKind.Document) ||
            Budget.DirectReferences || Budget.MaxResources is < 1 or > 250_000 ||
            Budget.MaxReferences is < 1 or > 1_000_000 ||
            Budget.MaxReadBytes is < 1 or > 4L * 1024 * 1024 * 1024 || MaxCandidates is < 1 or > MaximumCandidates ||
            Effects.Length > MaxCandidates)
        {
            throw new InvalidDataException("Invalid collection plan scope or limits.");
        }

        _ = WorkspaceIdentity.RequireDigest(GraphSha256);
        _ = WorkspaceIdentity.RequireDigest(RetentionSha256);
        _ = WorkspaceIdentity.RequireDigest(EvaluationSha256);
        _ = WorkspaceIdentity.RequireDigest(CandidateSha256);
        HashSet<WorkspaceId> workspaces = [.. Scope.Workspaces];
        HashSet<StorageDomainId> selected = [];
        if (Bindings.Length is < 1 or > 2048 ||
            !Bindings.Select(static binding => binding.Id)
                .SequenceEqual(Bindings.Select(static binding => binding.Id).Distinct().Order()))
        {
            throw new InvalidDataException("Invalid collection binding vector.");
        }

        foreach (CollectionPlanBinding binding in Bindings)
        {
            bool excluded = Scope.Domain is { } domain && binding.Domain != domain;
            if (binding.Excluded != excluded || !workspaces.Contains(binding.Workspace) ||
                binding.Kind == WorkspaceStorageKind.None ||
                !Enum.IsDefined(binding.Kind) || !Path.IsPathFullyQualified(binding.Location))
            {
                throw new InvalidDataException("Invalid collection binding.");
            }

            if (!excluded && (binding.Kind != WorkspaceStorageKind.DocumentStore ||
                              binding.NativeSchema != "document-catalog-2" ||
                              !selected.Add(binding.Domain)))
            {
                throw new InvalidDataException("Unsupported or duplicate native collection binding.");
            }
        }

        if (selected.Count == 0)
        {
            throw new InvalidDataException("Collection plan contains no supported domain.");
        }

        HashSet<ResourceIdentity> members = [];
        HashSet<ResourceIdentity> scheduled = [];
        foreach (CollectionEffect effect in Effects)
        {
            CollectionUnit unit = effect.Unit;
            if (unit.Blob.Kind != ResourceKind.Blob || unit.NativeReader || unit.ByteLength < 0 ||
                !selected.Contains(unit.Blob.Domain) ||
                (Scope.Family == ResourceKind.Document && unit.Descriptors.IsEmpty) ||
                !effect.After.SequenceEqual(effect.After.Distinct().Order(ResourceGraphResolver.IdentityOrder)) ||
                !effect.After.All(scheduled.Contains) || !scheduled.Add(unit.Blob) ||
                !unit.Descriptors.SequenceEqual(unit.Descriptors.Order(ResourceGraphResolver.IdentityOrder)))
            {
                throw new InvalidDataException("Invalid collection effect or dependency.");
            }

            _ = WorkspaceIdentity.RequireDigest(unit.Blob.NativeId);
            foreach (ResourceIdentity member in unit.Descriptors)
            {
                if (member.Kind != ResourceKind.Document || member.Domain != unit.Blob.Domain || !members.Add(member))
                {
                    throw new InvalidDataException("Invalid or duplicate collection descriptor.");
                }

                _ = WorkspaceIdentity.RequireDigest(member.NativeId);
            }
        }
    }

    internal static ImmutableArray<CollectionPlanBinding> ObserveBindings(GraphInspectionScope graph,
        CollectionScope scope) =>
    [
        .. graph.Bindings.OrderBy(static binding => binding.Id.Value).Select(binding => new CollectionPlanBinding(
            binding.Id.Value,
            binding.Workspace, binding.Domain.Id, binding.Domain.Kind, binding.Domain.Schema, binding.Domain.Location,
            scope.Domain is { } domain && binding.Domain.Id != domain))
    ];

    internal static string CandidateDigest(CollectionPlanningResult result, CancellationToken ct)
    {
        using ReferenceObservationIdentity.CanonicalHash hash = new(ct);
        hash.Text("cmwf-collection-candidate-inventory-v1");
        hash.Sequence(result.Candidates, static (writer, candidate) =>
        {
            writer.Identity(candidate.Unit.Blob);
            writer.Number(candidate.Unit.ByteLength);
            writer.Number(candidate.Unit.NativeReader ? 1 : 0);
            writer.Sequence(candidate.Unit.Descriptors, static (entry, id) => entry.Identity(id));
            writer.Sequence(candidate.Blockers, static (entry, blocker) => entry.Number((int)blocker));
        });
        return Convert.ToHexStringLower(hash.Finish());
    }

    internal static byte[] EncodeReceipt(Guid operation, string plan, Guid catalog, Guid? principal)
    {
        MessageBuilder message = new(Limits);
        Wire.Receipt.Builder root = Wire.Receipt.InitRoot(message);
        root.SetVersion(1);
        root.SetCapability(CollectionPlanner.Capability);
        root.SetOperation(WorkspaceIdentity.Encode(operation));
        root.SetPlan(WorkspaceIdentity.RequireDigest(plan));
        root.SetCatalog(WorkspaceIdentity.Encode(catalog));
        if (principal is { } owner)
        {
            root.SetPrincipal(WorkspaceIdentity.Encode(owner));
        }

        return Finish(message);
    }

    private static byte[] Finish(MessageBuilder message) =>
        CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));

    private static readonly MessageLimits Limits = MessageLimits.Default with
    {
        MaxMessageBytes = MaximumBytes - 8,
        MaxSegmentBytes = MaximumBytes - 8,
        MaxBuilderBytes = MaximumBytes - 8,
        MaxListElements = 250_000,
        MaxTextBytes = 4096,
        MaxSegments = 1
    };
}