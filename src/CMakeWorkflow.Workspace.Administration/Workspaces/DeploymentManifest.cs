using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core.Persistence;
using Wire = Capnp.Generated.DeploymentLifecycle;

namespace CMakeWorkflow.Developer.Workspaces;

internal sealed record DeploymentRoots(
    string Source,
    string Tooling,
    string History,
    string Experiment,
    string ActionCache,
    string EnvironmentState);

internal sealed record DeploymentEntry(
    string Path,
    bool Directory,
    long Length,
    string Sha256,
    ushort Mode,
    string? LinkTarget = null);

internal sealed record DeploymentStorageRoot(string Path, IReadOnlyList<DeploymentEntry> Entries);

internal sealed record DeploymentManifest(
    string Workspace,
    string WorkspaceId,
    string LedgerFormat,
    ushort CatalogVersion,
    ushort UpgradeTargetEpoch,
    bool UnixModes,
    string RuntimeId,
    DeploymentRoots Roots,
    IReadOnlyList<DeploymentEntry> Entries)
{
    internal IReadOnlyList<DeploymentStorageRoot> ExternalRoots { get; init; } = [];
    internal const int MaximumFrameBytes = (16 * 1024 * 1024) + 8;
    internal const int MaximumEntries = 16_384;
    internal const int MaximumExternalEntries = 65_536;

    private static readonly MessageLimits Limits = MessageLimits.Default with
    {
        MaxMessageBytes = MaximumFrameBytes - 8,
        MaxSegmentBytes = MaximumFrameBytes - 8,
        MaxBuilderBytes = MaximumFrameBytes - 8,
        MaxListElements = MaximumExternalEntries,
        MaxTextBytes = 16_384,
        MaxSegments = 1
    };

    internal byte[] Encode()
    {
        MessageBuilder message = new(Limits);
        Wire.DeploymentManifest.Builder root = Wire.DeploymentManifest.InitRoot(message);
        root.SetVersion(ExternalRoots.Count == 0 ? (ushort)1 : (ushort)2);
        root.SetWorkspace(Workspace);
        root.SetWorkspaceId(WorkspaceId);
        root.SetLedgerFormat(LedgerFormat);
        root.SetCatalogVersion(CatalogVersion);
        root.SetUpgradeTargetEpoch(UpgradeTargetEpoch);
        root.SetUnixModes(UnixModes);
        root.SetRuntimeId(RuntimeId);
        root.SetSourceRoot(Roots.Source);
        root.SetToolingRoot(Roots.Tooling);
        root.SetHistoryRoot(Roots.History);
        root.SetExperimentRoot(Roots.Experiment);
        root.SetActionCacheRoot(Roots.ActionCache);
        root.SetEnvironmentStateRoot(Roots.EnvironmentState);
        Wire.DeploymentManifest.EntriesListBuilder entries = root.InitEntries(Entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            WriteEntry(entries[i], Entries[i]);
        }

        if (ExternalRoots.Count > 0)
        {
            Wire.DeploymentManifest.ExternalRootsListBuilder roots = root.InitExternalRoots(ExternalRoots.Count);
            for (int i = 0; i < roots.Count; i++)
            {
                DeploymentStorageRoot source = ExternalRoots[i];
                roots[i].SetPath(source.Path);
                Wire.StorageRoot.EntriesListBuilder files = roots[i].InitEntries(source.Entries.Count);
                for (int j = 0; j < files.Count; j++)
                {
                    WriteEntry(files[j], source.Entries[j]);
                }
            }
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    private static void WriteEntry(Wire.Entry.Builder target, DeploymentEntry entry)
    {
        target.SetPath(entry.Path);
        target.SetDirectory(entry.Directory);
        target.SetLength((ulong)entry.Length);
        target.SetSha256(entry.Sha256);
        target.SetMode(entry.Mode);
        if (entry.LinkTarget is { } link)
        {
            target.SetLinkTarget(link);
        }
    }

    private static DeploymentEntry ReadEntry(Wire.Entry.Reader entry, bool unixModes, bool allowLinks = false)
    {
        string? path = entry.DecodePath();
        string? hash = entry.DecodeSha256();
        string? link = entry.DecodeLinkTarget();
        return path is null || hash is null || entry.Length > long.MaxValue || entry.Mode > 511 ||
               (!unixModes && entry.Mode != 0) ||
               (entry.Directory || link is not null
                   ? entry.Length != 0 || hash.Length != 0
                   : !ArtifactStoreFiles.IsCanonicalHex(hash, 64)) ||
               (link is not null &&
                (!allowLinks || !unixModes || entry.Directory || entry.Mode != 0 || link.Length == 0))
            ? throw new InvalidDataException("Invalid deployment manifest entry.")
            : new(path, entry.Directory, (long)entry.Length, hash, entry.Mode, link);
    }

    internal static ushort NextEpoch(string? ledger) => ledger switch
    {
        "binary-9" => 10,
        "binary-10" => 11,
        "binary-11" => 12,
        "binary-12" => 13,
        _ => 0
    };

    internal static DeploymentManifest Decode(ReadOnlySpan<byte> bytes)
    {
        Wire.DeploymentManifest.Reader root = Wire.DeploymentManifest.ReadRoot(FrameCodec.Read(bytes, Limits));
        string? workspace = root.DecodeWorkspace();
        string? id = root.DecodeWorkspaceId();
        string? ledger = root.DecodeLedgerFormat();
        string? runtime = root.DecodeRuntimeId();
        if (root.Version is not (1 or 2) || root.Entries.Count > MaximumEntries || workspace is null ||
            !Path.IsPathFullyQualified(workspace) ||
            string.IsNullOrWhiteSpace(runtime) || !ArtifactStoreFiles.IsCanonicalHex(id, 32) ||
            ledger is not ("binary-9" or "binary-10" or "binary-11" or "binary-12" or "binary-13") ||
            root.CatalogVersion is not (0 or 4) ||
            (root.UpgradeTargetEpoch != 0 && root.UpgradeTargetEpoch != NextEpoch(ledger)))
        {
            throw new InvalidDataException("Unsupported deployment manifest identity or version.");
        }

        List<DeploymentEntry> entries = [];
        foreach (Wire.Entry.Reader entry in root.Entries)
        {
            entries.Add(ReadEntry(entry, root.UnixModes));
        }

        List<DeploymentStorageRoot> external = [];
        foreach (Wire.StorageRoot.Reader storage in root.ExternalRoots)
        {
            string? path = storage.DecodePath();
            if (path is null || !Path.IsPathFullyQualified(path) || storage.Entries.Count == 0 ||
                (external.Count > 0 && string.CompareOrdinal(external[^1].Path, path) >= 0))
            {
                throw new InvalidDataException("Invalid or unordered external storage root.");
            }

            List<DeploymentEntry> files = [];
            foreach (Wire.Entry.Reader file in storage.Entries)
            {
                files.Add(ReadEntry(file, root.UnixModes, allowLinks: true));
            }

            external.Add(new(path, files));
        }

        DeploymentRoots roots = new(root.DecodeSourceRoot() ?? "", root.DecodeToolingRoot() ?? "",
            root.DecodeHistoryRoot() ?? "", root.DecodeExperimentRoot() ?? "", root.DecodeActionCacheRoot() ?? "",
            root.DecodeEnvironmentStateRoot() ?? "");
        DeploymentManifest manifest = new(workspace, id!, ledger, root.CatalogVersion, root.UpgradeTargetEpoch,
            root.UnixModes, runtime, roots, entries)
        {
            ExternalRoots = external
        };
        return bytes.SequenceEqual(manifest.Encode())
            ? manifest
            : throw new InvalidDataException("Deployment manifest is not canonical.");
    }
}