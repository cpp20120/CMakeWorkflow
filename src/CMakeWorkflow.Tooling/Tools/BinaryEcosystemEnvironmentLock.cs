using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Tooling.Provisioning;
using Wire = Capnp.Generated.ManagedToolchain;

namespace CMakeWorkflow.Tooling.Tools;

internal static class BinaryEcosystemEnvironmentLock
{
    internal static byte[] Encode(EcosystemEnvironmentLock document)
    {
        MessageBuilder message = new(ManagedToolchainWire.Limits);
        Wire.EcosystemEnvironmentLock.Builder root = Wire.EcosystemEnvironmentLock.InitRoot(message);
        root.SetFormatVersion(1);
        root.SetEcosystem(document.Ecosystem);
        root.SetCatalogRevision(document.CatalogRevision);
        root.SetPlatform(document.Host.Platform.ToString());
        root.SetArchitecture(document.Host.Architecture);
        ManagedToolchainWire.WriteRelease(root.InitRuntime(), document.Runtime);
        if (document.ManagerDistribution is { } manager)
        {
            ManagedToolchainWire.WriteRelease(root.InitManagerDistribution(), manager);
        }

        root.SetManagerId(document.ManagerId);
        root.SetManagerVersion(document.ManagerVersion);
        root.SetRuntimeExecutable(document.RuntimeExecutable);
        root.SetManagerEntryPoint(document.ManagerEntryPoint);
        root.SetRuntimeAllowsLinks(document.RuntimeAllowsLinks);
        root.SetManagerAllowsLinks(document.ManagerAllowsLinks);
        root.SetRuntimeExpandedByteLimit(document.RuntimeExpandedByteLimit);
        if (document.SdkWorkload is { } workload)
        {
            root.SetSdkWorkload(workload);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    internal static string Identity(ReadOnlySpan<byte> frame) =>
        ManagedToolchainWire.Identity("cmwf-managed-ecosystem-environment-v1\n"u8, frame);

    internal static EcosystemEnvironmentLock Decode(ReadOnlySpan<byte> frame)
    {
        Wire.EcosystemEnvironmentLock.Reader root =
            Wire.EcosystemEnvironmentLock.ReadRoot(FrameCodec.Read(frame, ManagedToolchainWire.Limits));
        if (root.FormatVersion != 1 || root.RuntimeExpandedByteLimit is < 0 or > 1024L * 1024 * 1024 ||
            !Enum.TryParse(root.DecodePlatform(), out ToolPlatform platform) || !Enum.IsDefined(platform))
        {
            throw new InvalidDataException("Unsupported ecosystem environment lock.");
        }

        string architecture = Segment(root.DecodeArchitecture());
        string runtimePath = RelativePath(root.DecodeRuntimeExecutable());
        string managerPath = RelativePath(root.DecodeManagerEntryPoint());
        string rid = ManagedComponentCatalog.Rid(ManagedComponentCatalog.Host(platform, architecture));
        ManagedToolRelease runtime = CheckRelease(ManagedToolchainWire.ReadRelease(root.Runtime), rid);
        ManagedToolRelease? manager = root.HasManagerDistribution
            ? CheckRelease(ManagedToolchainWire.ReadRelease(root.ManagerDistribution), rid)
            : null;
        EcosystemEnvironmentLock document = new(Segment(root.DecodeEcosystem()), Segment(root.DecodeCatalogRevision()),
            new(platform, architecture), runtime, manager, Segment(root.DecodeManagerId()),
            Segment(root.DecodeManagerVersion()),
            runtimePath, managerPath, root.RuntimeAllowsLinks, root.ManagerAllowsLinks, root.RuntimeExpandedByteLimit)
        {
            SdkWorkload = root.HasSdkWorkload ? Segment(root.DecodeSdkWorkload()) : null
        };
        return frame.SequenceEqual(Encode(document))
            ? document
            : throw new InvalidDataException("Ecosystem environment lock is not canonical.");
    }

    private static ManagedToolRelease CheckRelease(ManagedToolRelease release, string rid)
    {
        _ = Segment(release.Id);
        _ = Segment(release.Version);
        ManagedEnvironmentLocks.RequireDigest(release.Sha256);
        ManagedEnvironmentLocks.RequireDigest(release.TreeSha256);
        _ = ArtifactSource.FromRelease(release);
        return release.Platform == rid
            ? release
            : throw new InvalidDataException("Environment release targets a different host.");
    }

    private static string RelativePath(string? value)
    {
        if (value is null or { Length: > 1024 })
        {
            throw new InvalidDataException("Environment executable path is missing or oversized.");
        }

        foreach (string part in value.Split('/'))
        {
            _ = Segment(part);
        }

        return value;
    }

    private static string Segment(string? value) =>
        value is { Length: > 0 and <= 128 } && value is not ("." or "..") &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '+')
            ? value
            : throw new InvalidDataException("Invalid environment lock path segment.");
}