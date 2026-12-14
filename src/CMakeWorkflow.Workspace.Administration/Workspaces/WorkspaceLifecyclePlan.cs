using System.Collections.Immutable;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents.Workspaces;
using Wire = Capnp.Generated.WorkspaceLifecycle;

namespace CMakeWorkflow.Developer.Workspaces;

internal sealed record WorkspaceLifecyclePlan(
    WorkspaceLifecycleKind Kind,
    Guid Catalog,
    WorkspaceId Workspace,
    WorkspaceRevision Revision,
    WorkspaceLifecycleState State,
    Guid Operation,
    string Archive,
    string? ArchiveSha,
    string Runtime,
    string Retention,
    string History,
    WorkspaceDescriptor Descriptor,
    ImmutableArray<WorkspaceStorageBinding> Bindings,
    ImmutableArray<DeploymentStorageRoot> Roots,
    byte[]? Deployment,
    ImmutableArray<string> Vacant,
    ImmutableArray<string> Destinations,
    ImmutableArray<WorkspaceLifecycleEvidence> Evidence)
{
    internal const string Manifest = "workspace-archive.capnp";

    private static readonly MessageLimits Limits = MessageLimits.Default with
    {
        MaxMessageBytes = WorkspaceCatalog.MaximumLifecycleFrame - 8,
        MaxSegmentBytes = WorkspaceCatalog.MaximumLifecycleFrame - 8,
        MaxBuilderBytes = WorkspaceCatalog.MaximumLifecycleFrame - 8,
        MaxListElements = DeploymentManifest.MaximumExternalEntries,
        MaxTextBytes = 16_384,
        MaxSegments = 1
    };

    internal byte[] Encode()
    {
        Validate();
        MessageBuilder message = new(Limits);
        Wire.LifecyclePlan.Builder root = Wire.LifecyclePlan.InitRoot(message);
        root.SetVersion(1);
        root.SetKind((ushort)Kind);
        root.SetCatalog(WorkspaceIdentity.Encode(Catalog));
        root.SetWorkspace(WorkspaceIdentity.Encode(Workspace.Value));
        root.SetRevision(Revision.Value);
        root.SetState((ushort)State);
        root.SetOperation(WorkspaceIdentity.Encode(Operation));
        root.SetArchive(Archive);
        if (ArchiveSha is { } sha)
        {
            root.SetArchiveSha(WorkspaceIdentity.RequireDigest(sha));
        }

        root.SetRuntime(Runtime);
        root.SetRetention(WorkspaceIdentity.RequireDigest(Retention));
        root.SetHistory(WorkspaceIdentity.RequireDigest(History));
        root.SetDescriptor(WorkspaceWire.Encode(Descriptor));
        if (Deployment is { } native)
        {
            root.SetDeployment(native);
        }

        Wire.LifecyclePlan.VacantListBuilder vacant = root.InitVacant(Vacant.Length);
        for (int i = 0; i < vacant.Count; i++)
        {
            vacant.Set(i, Vacant[i]);
        }

        Wire.LifecyclePlan.DestinationsListBuilder destinations = root.InitDestinations(Destinations.Length);
        for (int i = 0; i < destinations.Count; i++)
        {
            destinations.Set(i, Destinations[i]);
        }

        Wire.LifecyclePlan.DomainBindingsListBuilder bindings = root.InitDomainBindings(Bindings.Length);
        for (int i = 0; i < bindings.Count; i++)
        {
            WorkspaceStorageBinding item = Bindings[i];
            bindings[i].SetId(WorkspaceIdentity.Encode(item.Id.Value));
            bindings[i].SetDomain(WorkspaceIdentity.Encode(item.Domain.Id.Value));
            bindings[i].SetKind((ushort)item.Domain.Kind);
            bindings[i].SetPath(item.Domain.Location);
            bindings[i].SetSchema(item.Domain.Schema);
            bindings[i].SetCapabilities((uint)item.Domain.Capabilities);
            bindings[i].SetTenant(WorkspaceIdentity.Encode(item.Domain.Tenant.Value));
            bindings[i].SetAuthority(WorkspaceIdentity.Encode(item.Domain.Authority.Value));
        }

        Wire.LifecyclePlan.EvidenceListBuilder evidence = root.InitEvidence(Evidence.Length);
        for (int i = 0; i < evidence.Count; i++)
        {
            evidence[i].SetDocument(Evidence[i].Document);
            evidence[i].SetBlob(Evidence[i].Blob);
            evidence[i].SetLength(Evidence[i].Length);
        }

        Wire.LifecyclePlan.RootsListBuilder roots = root.InitRoots(Roots.Length);
        for (int i = 0; i < roots.Count; i++)
        {
            roots[i].SetPath(Roots[i].Path);
            Wire.Root.FilesListBuilder files = roots[i].InitFiles(Roots[i].Entries.Count);
            for (int j = 0; j < files.Count; j++)
            {
                DeploymentEntry entry = Roots[i].Entries[j];
                files[j].SetPath(entry.Path);
                files[j].SetDirectory(entry.Directory);
                files[j].SetLength(entry.Length);
                files[j].SetSha(entry.Sha256);
                files[j].SetMode(entry.Mode);
            }
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    internal static WorkspaceLifecyclePlan Decode(ReadOnlySpan<byte> bytes)
    {
        Wire.LifecyclePlan.Reader root = Wire.LifecyclePlan.ReadRoot(FrameCodec.Read(bytes, Limits));
        if (root.Version != 1 || root.DomainBindings.Count > 510 || root.Roots.Count > 511 || root.Vacant.Count > 511 ||
            root.Destinations.Count is < 1 or > 511 || root.Evidence.Count > 16_384 ||
            WorkspaceWire.Decode(root.Descriptor) is not WorkspaceDescriptor descriptor)
        {
            throw new InvalidDataException("Unsupported Workspace lifecycle frame.");
        }

        WorkspaceId workspace = new(WorkspaceIdentity.Parse(root.DecodeWorkspace()));
        ImmutableArray<WorkspaceStorageBinding>.Builder bindings =
            ImmutableArray.CreateBuilder<WorkspaceStorageBinding>(root.DomainBindings.Count);
        foreach (Wire.Binding.Reader binding in root.DomainBindings)
        {
            bindings.Add(new(new(WorkspaceIdentity.Parse(binding.DecodeId())), workspace,
                new(new(WorkspaceIdentity.Parse(binding.DecodeDomain())), (WorkspaceStorageKind)binding.Kind,
                    WorkspaceIdentity.RequireText(binding.DecodePath()),
                    WorkspaceIdentity.RequireText(binding.DecodeSchema(), 128),
                    (WorkspaceStorageCapabilities)binding.Capabilities,
                    new(WorkspaceIdentity.Parse(binding.DecodeTenant())),
                    new(WorkspaceIdentity.Parse(binding.DecodeAuthority())), WorkspaceStorageMode.Dedicated, null)));
        }

        ImmutableArray<DeploymentStorageRoot>.Builder roots =
            ImmutableArray.CreateBuilder<DeploymentStorageRoot>(root.Roots.Count);
        foreach (Wire.Root.Reader storage in root.Roots)
        {
            List<DeploymentEntry> files = [];
            foreach (Wire.File.Reader file in storage.Files)
            {
                files.Add(new(WorkspaceIdentity.RequireText(file.DecodePath()), file.Directory, file.Length,
                    file.DecodeSha() ?? "", file.Mode));
            }

            roots.Add(new(WorkspaceIdentity.RequireText(storage.DecodePath()), files));
        }

        ImmutableArray<string>.Builder vacant = ImmutableArray.CreateBuilder<string>(root.Vacant.Count);
        for (int i = 0; i < root.Vacant.Count; i++)
        {
            vacant.Add(WorkspaceIdentity.RequireText(root.Vacant.Decode(i)));
        }

        ImmutableArray<string>.Builder destinations = ImmutableArray.CreateBuilder<string>(root.Destinations.Count);
        for (int i = 0; i < root.Destinations.Count; i++)
        {
            destinations.Add(WorkspaceIdentity.RequireText(root.Destinations.Decode(i)));
        }

        ImmutableArray<WorkspaceLifecycleEvidence>.Builder evidence =
            ImmutableArray.CreateBuilder<WorkspaceLifecycleEvidence>(root.Evidence.Count);
        foreach (Wire.Evidence.Reader item in root.Evidence)
        {
            evidence.Add(new(WorkspaceIdentity.RequireDigest(item.DecodeDocument()),
                WorkspaceIdentity.RequireDigest(item.DecodeBlob()), item.Length));
        }

        WorkspaceLifecyclePlan result = new((WorkspaceLifecycleKind)root.Kind,
            WorkspaceIdentity.Parse(root.DecodeCatalog()), workspace,
            new(root.Revision), (WorkspaceLifecycleState)root.State, WorkspaceIdentity.Parse(root.DecodeOperation()),
            WorkspaceIdentity.RequireText(root.DecodeArchive()), root.DecodeArchiveSha(),
            WorkspaceIdentity.RequireText(root.DecodeRuntime(), 64),
            WorkspaceIdentity.RequireDigest(root.DecodeRetention()),
            WorkspaceIdentity.RequireDigest(root.DecodeHistory()), descriptor,
            bindings.MoveToImmutable(), roots.MoveToImmutable(), root.HasDeployment ? root.Deployment.ToArray() : null,
            vacant.MoveToImmutable(), destinations.MoveToImmutable(), evidence.MoveToImmutable());
        return bytes.SequenceEqual(result.Encode())
            ? result
            : throw new InvalidDataException("Workspace lifecycle frame is not canonical.");
    }

    private void Validate()
    {
        bool capture = Kind == WorkspaceLifecycleKind.Archive;
        if (Kind is not (WorkspaceLifecycleKind.Archive or WorkspaceLifecycleKind.Restore
                or WorkspaceLifecycleKind.Retirement) ||
            !Enum.IsDefined(State) ||
            (Kind != WorkspaceLifecycleKind.Restore && State != WorkspaceLifecycleState.Active) ||
            Descriptor.Id != Workspace || Descriptor.Revision != Revision || Revision.Value < 1 ||
            !Path.IsPathFullyQualified(Archive) || capture == (ArchiveSha is not null) || capture == Roots.IsEmpty ||
            (!capture && Deployment is not null) || (Kind != WorkspaceLifecycleKind.Restore && !Vacant.IsEmpty) ||
            !Ordered(Roots.Select(static item => item.Path)) || !Ordered(Vacant) || !Ordered(Destinations) ||
            capture == Evidence.IsEmpty || !Ordered(Evidence.Select(static item => item.Document)) ||
            Evidence.Any(static item => item.Length < 8) || Destinations.IsEmpty ||
            Destinations.Any(static path => !Path.IsPathFullyQualified(path)) ||
            Vacant.Any(path => !Destinations.Contains(path)) ||
            (capture && !Roots.Select(static item => item.Path).SequenceEqual(Destinations)) ||
            Bindings.Select(static binding => binding.Id).Distinct().Count() != Bindings.Length ||
            Bindings.Select(static binding => binding.Domain.Id).Distinct().Count() != Bindings.Length ||
            !Bindings.Select(static binding => binding.Id.Value)
                .SequenceEqual(Bindings.Select(static binding => binding.Id.Value).Order()) ||
            Bindings.Any(binding => binding.Workspace != Workspace ||
                                    binding.Domain.Mode != WorkspaceStorageMode.Dedicated ||
                                    binding.Domain.Kind == WorkspaceStorageKind.None ||
                                    !Enum.IsDefined(binding.Domain.Kind) ||
                                    !Path.IsPathFullyQualified(binding.Domain.Location)))
        {
            throw new InvalidDataException("Invalid Workspace lifecycle identity, scope or layout.");
        }

        foreach (DeploymentStorageRoot storage in Roots)
        {
            if (!Path.IsPathFullyQualified(storage.Path) || storage.Entries.Count == 0 ||
                !Ordered(storage.Entries.Select(static item => item.Path)) ||
                storage.Entries[0].Path != "." || storage.Entries.Any(static file =>
                    file.LinkTarget is not null || file.Mode > 511 || file.Length < 0 || !SafeRelative(file.Path) ||
                    (file.Directory
                        ? file.Length != 0 || file.Sha256.Length != 0
                        : file.Sha256.Length != 64 || !file.Sha256.All(char.IsAsciiHexDigitLower))))
            {
                throw new InvalidDataException("Invalid native inventory in Workspace archive.");
            }
        }
    }

    private static bool SafeRelative(string path) => path == "." ||
                                                     (!Path.IsPathRooted(path) &&
                                                      !path.Contains('\\', StringComparison.Ordinal) &&
                                                      !path.Contains(':', StringComparison.Ordinal) &&
                                                      path.Split('/').All(static segment =>
                                                          segment is not ("" or "." or "..")));

    private static bool Ordered(IEnumerable<string> paths) =>
        paths.SequenceEqual(paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
}