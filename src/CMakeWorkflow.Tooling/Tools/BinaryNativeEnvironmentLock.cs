using System.Collections.Immutable;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Tooling.Provisioning;
using Wire = Capnp.Generated.NativeToolchain;

namespace CMakeWorkflow.Tooling.Tools;

internal sealed record NativeComponentIdentity(
    string Id,
    string Provider,
    string Version,
    ProvisioningOrigin Origin,
    string? Archive,
    string? Tree);

internal sealed record NativeEnvironmentLock(
    ProvisioningHost Host,
    NativeToolchainOptions Options,
    ImmutableArray<NativeComponentIdentity> Components,
    string ExecutionFingerprint);

internal static class BinaryNativeEnvironmentLock
{
    internal static byte[] Encode(NativeEnvironmentLock document)
    {
        MessageBuilder message = new(ManagedToolchainWire.Limits);
        Wire.ExecutionLock.Builder root = Wire.ExecutionLock.InitRoot(message);
        root.SetFormatVersion(1);
        WritePortable(root.InitPortable(), document);
        root.SetExecutionFingerprint(document.ExecutionFingerprint);
        root.SetVisualStudioInstance(document.Options.VisualStudioInstance);
        root.SetMsvcToolset(document.Options.MsvcToolset);
        root.SetDeveloperDirectory(document.Options.DeveloperDirectory);
        root.SetStandaloneCompiler(document.Options.StandaloneCompiler);
        root.SetSdkVersion(document.Options.SdkVersion);
        root.SetManagedCompiler(document.Options.UseManagedCompiler);
        root.SetManagedSdk(document.Options.SdkPolicy == NativeSdkPolicy.ManagedOnly);
        root.SetManagedBuildTools(document.Options.IncludeManagedBuildTools);
        return Frame(message);
    }

    internal static string PortableIdentity(NativeEnvironmentLock document)
    {
        MessageBuilder message = new(ManagedToolchainWire.Limits);
        WritePortable(Wire.PortableEnvironment.InitRoot(message), document);
        return ManagedToolchainWire.Identity("cmwf-native-portable-environment-v1\n"u8, Frame(message));
    }

    internal static string Identity(ReadOnlySpan<byte> frame) =>
        ManagedToolchainWire.Identity("cmwf-native-execution-lock-v1\n"u8, frame);

    internal static NativeEnvironmentLock Decode(ReadOnlySpan<byte> frame)
    {
        Wire.ExecutionLock.Reader root =
            Wire.ExecutionLock.ReadRoot(FrameCodec.Read(frame, ManagedToolchainWire.Limits));
        Wire.PortableEnvironment.Reader portable = root.Portable;
        if (root.FormatVersion != 1 || portable.FormatVersion != 1 || portable.Components.Count is < 2 or > 16 ||
            !Enum.TryParse(portable.DecodeHostOs(), out ToolPlatform platform) ||
            platform is not (ToolPlatform.MacOS or ToolPlatform.Windows) ||
            !Enum.TryParse(portable.DecodeCompiler(), out NativeCompiler compiler))
        {
            throw new InvalidDataException("Unsupported native execution lock.");
        }

        string fingerprint = root.DecodeExecutionFingerprint() ?? "";
        ManagedEnvironmentLocks.RequireDigest(fingerprint);
        ImmutableArray<NativeComponentIdentity>.Builder components =
            ImmutableArray.CreateBuilder<NativeComponentIdentity>();
        foreach (Wire.ComponentIdentity.Reader item in portable.Components)
        {
            string? archive = item.DecodeArchiveSha256();
            string? tree = item.DecodeTreeSha256();
            if (!Enum.TryParse(item.DecodeOrigin(), out ProvisioningOrigin origin) || !Enum.IsDefined(origin))
            {
                throw new InvalidDataException("Unknown native component origin.");
            }

            if (origin == ProvisioningOrigin.Managed)
            {
                ManagedEnvironmentLocks.RequireDigest(archive ?? "");
                ManagedEnvironmentLocks.RequireDigest(tree ?? "");
            }
            else if (archive is not null || tree is not null)
            {
                throw new InvalidDataException("Installed SDK identity cannot claim a managed payload digest.");
            }

            components.Add(new(item.DecodeId() ?? "", item.DecodeProvider() ?? "", item.DecodeVersion() ?? "", origin,
                archive, tree));
        }

        ProvisioningHost host = new(platform, portable.DecodeHostArchitecture() ?? "");
        ProvisioningTarget target = new(portable.DecodeTargetOs() ?? "", portable.DecodeTargetArchitecture() ?? "",
                portable.DecodeTargetAbi() ?? "")
        { Triple = portable.DecodeTargetTriple() };
        string compilerId = root.ManagedCompiler ? "llvm" : "native-compiler";
        NativeComponentIdentity selected = components.Single(item => item.Id == compilerId);
        NativeToolchainOptions options = new(new("11111111-1111-4111-8111-111111111111"), target, compiler,
            selected.Version, root.DecodeSdkVersion(),
            SdkPolicy: root.ManagedSdk ? NativeSdkPolicy.ManagedOnly : NativeSdkPolicy.SystemOnly,
            VisualStudioInstance: root.DecodeVisualStudioInstance(), MsvcToolset: root.DecodeMsvcToolset(),
            DeveloperDirectory: root.DecodeDeveloperDirectory(), DeploymentTarget: portable.DecodeDeploymentTarget(),
            StandaloneCompiler: root.DecodeStandaloneCompiler(), IncludeManagedBuildTools: root.ManagedBuildTools,
            UseManagedCompiler: root.ManagedCompiler);
        NativeToolchainProvisioning.Validate(options, host);
        NativeEnvironmentLock document = new(host, options, components.ToImmutable(), fingerprint);
        return frame.SequenceEqual(Encode(document))
            ? document
            : throw new InvalidDataException("Noncanonical native environment lock.");
    }

    private static void WritePortable(Wire.PortableEnvironment.Builder value, NativeEnvironmentLock document)
    {
        value.SetFormatVersion(1);
        value.SetHostOs(document.Host.Platform.ToString());
        value.SetHostArchitecture(document.Host.Architecture);
        value.SetTargetOs(document.Options.Target.OperatingSystem);
        value.SetTargetArchitecture(document.Options.Target.Architecture);
        value.SetTargetAbi(document.Options.Target.Abi);
        value.SetTargetTriple(document.Options.Target.Triple);
        value.SetCompiler(document.Options.Compiler.ToString());
        value.SetDeploymentTarget(document.Options.DeploymentTarget);
        Wire.PortableEnvironment.ComponentsListBuilder items = value.InitComponents(document.Components.Length);
        int i = 0;
        foreach (NativeComponentIdentity item in document.Components.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            Wire.ComponentIdentity.Builder entry = items[i++];
            entry.SetId(item.Id);
            entry.SetProvider(item.Provider);
            entry.SetVersion(item.Version);
            entry.SetOrigin(item.Origin.ToString());
            entry.SetArchiveSha256(item.Archive);
            entry.SetTreeSha256(item.Tree);
        }
    }

    private static byte[] Frame(MessageBuilder message) =>
        CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
}