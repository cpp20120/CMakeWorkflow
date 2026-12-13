using CMakeWorkflow.Core.Persistence;
using System.Text.Json.Serialization;

namespace CMakeWorkflow.Tooling.Tools;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(VcpkgProjectReceipt))]
internal sealed partial class ManagedEnvironmentJson : JsonSerializerContext;

public static class ManagedEnvironmentLocks
{
    internal static byte[] Serialize() => ManagedEnvironmentIdentity.SerializeEnvironment();
    internal static string Hash(ReadOnlySpan<byte> bytes) => ManagedEnvironmentIdentity.Hash(bytes);

    internal static void RequireDigest(string digest)
    {
        if (digest is not { Length: 64 } || digest.Any(c => !char.IsAsciiHexDigitLower(c)))
        {
            throw new ArgumentException("Expected a lowercase SHA-256 digest.", nameof(digest));
        }
    }

    public static async Task VerifyAsync(string digest, CancellationToken ct)
        => _ = await ReadAsync(digest, ct);

    internal static Task<ToolchainEnvironmentLock?> ReadAsync(string digest, CancellationToken ct) =>
        ReadAsync(digest, ManagedToolStore.GetRoot(), ct);

    internal static async Task<ToolchainEnvironmentLock?> ReadAsync(string digest, string store, CancellationToken ct)
    {
        RequireDigest(digest);
        string binary = ManifestPath(digest, binary: true, store: store);
        if (File.Exists(binary))
        {
            byte[] frame = await ManagedToolchainWire.ReadBoundedAsync(binary, ct);

            return digest == Hash(Serialize())
                ? (!frame.AsSpan().SequenceEqual(LegacyFrame())
                    ? throw new InvalidDataException(
                        "The binary environment lock differs from its approved legacy identity.")
                    : null)
                : BinaryEnvironmentLock.Identity(frame) == digest
                    ? BinaryEnvironmentLock.Decode(frame)
                    : throw new InvalidDataException(
                        "The binary environment lock differs from its approved identity.");
        }

        string path = ManifestPath(digest, binary: false, store: store);
        if (!File.Exists(path))
        {
            throw new InvalidDataException(
                $"Environment lock {digest} is missing. Install it using tooling lock --write.");
        }

        byte[] expected = Serialize();
        byte[] actual = await ManagedToolchainWire.ReadBoundedAsync(path, ct);
        return Hash(actual) != digest
            ? throw new InvalidDataException(
                "The environment lock differs from this CLI's pinned Linux toolchain or its approved SHA-256.")
            : Hash(expected) == digest
                ? null
                : ToolchainEnvironment.Validate(actual);
    }

    internal static async Task<ToolchainEnvironmentLock> ReadBinaryAsync(string digest, CancellationToken ct)
    {
        RequireDigest(digest);
        byte[] frame = await ManagedToolchainWire.ReadBoundedAsync(ManifestPath(digest, binary: true), ct);
        return BinaryEnvironmentLock.Identity(frame) == digest
            ? BinaryEnvironmentLock.Decode(frame)
            : throw new InvalidDataException("The binary environment lock differs from its approved identity.");
    }

    // V1 consumers bind the original pinned SDK digest, without a generator constraint.
    // Store its exact catalog equivalent as a canonical frame; never accept this alias
    // as a native approval (ReadBinaryAsync retains its domain-separated identity check).
    private static byte[] LegacyFrame()
    {
        (ToolchainEnvironmentLock? environment, ToolchainDiagnostic? error) = ToolchainEnvironment.Resolve(
            ToolchainEnvironment.Native("Ninja Multi-Config",
            [
                new("cmake", ManagedReleases.CMakeRelease.Version), new("ninja", ManagedReleases.NinjaRelease.Version),
                new("llvm", ManagedReleases.LlvmRelease.Version), new("sysroot", ManagedReleases.SysrootRelease.Version)
            ]),
            ManagedComponentCatalog.Components);
        return BinaryEnvironmentLock.Encode(environment ?? throw new InvalidDataException(error?.Message));
    }

    internal static Task WriteLegacyIdentityAsync(CancellationToken ct) =>
        PublishAsync(LegacyFrame(), Hash(Serialize()), ct);

    internal static Task WriteBinaryAsync(byte[] frame, string digest, CancellationToken ct)
    {
        _ = BinaryEnvironmentLock.Decode(frame);
        return BinaryEnvironmentLock.Identity(frame) != digest
            ? throw new InvalidDataException("Cannot publish an environment lock under a different digest.")
            : PublishAsync(frame, digest, ct);
    }

    private static async Task PublishAsync(byte[] frame, string digest, CancellationToken ct, bool native = false,
        string? ecosystemStore = null)
    {
        RequireDigest(digest);
        string store = ecosystemStore ?? ManagedToolStore.GetRoot();
        using FileStream deployment = DeploymentStorageLease.Open(store);
        string path = ecosystemStore is null
            ? ManifestPath(digest, binary: true, native, store)
            : EcosystemManifestPath(digest, store);
        ManagedToolStore.EnsureDirectory(Path.GetDirectoryName(path)!);
        try
        {
            await ProvisioningInterruption.PauseAsync("before-environment-publication", ct);
            await ManagedToolchainWire.PublishAsync(path, frame, ct);
        }
        catch (IOException) when (File.Exists(path))
        {
            byte[] existing = await ManagedToolchainWire.ReadBoundedAsync(path, ct);
            if (!existing.AsSpan().SequenceEqual(frame))
            {
                throw new InvalidDataException("The binary environment lock differs from its approved identity.");
            }
        }
    }

    internal static async Task<string> PublishNativeAsync(NativeEnvironmentLock document, CancellationToken ct)
    {
        byte[] frame = BinaryNativeEnvironmentLock.Encode(document);
        _ = BinaryNativeEnvironmentLock.Decode(frame);
        string digest = BinaryNativeEnvironmentLock.Identity(frame);
        await PublishAsync(frame, digest, ct, native: true);
        return digest;
    }

    internal static Task<NativeEnvironmentLock> ReadNativeAsync(string digest, CancellationToken ct) =>
        ReadNativeAsync(digest, ManagedToolStore.GetRoot(), ct);

    internal static async Task<NativeEnvironmentLock> ReadNativeAsync(string digest, string store, CancellationToken ct)
    {
        RequireDigest(digest);
        byte[] frame =
            await ManagedToolchainWire.ReadBoundedAsync(ManifestPath(digest, binary: true, native: true, store: store),
                ct);
        return BinaryNativeEnvironmentLock.Identity(frame) == digest
            ? BinaryNativeEnvironmentLock.Decode(frame)
            : throw new InvalidDataException("Native environment lock differs from the requested identity.");
    }

    internal static async Task<string> PublishEcosystemAsync(EcosystemEnvironmentLock document, string store,
        CancellationToken ct)
    {
        byte[] frame = BinaryEcosystemEnvironmentLock.Encode(document);
        _ = BinaryEcosystemEnvironmentLock.Decode(frame);
        string digest = BinaryEcosystemEnvironmentLock.Identity(frame);
        await PublishAsync(frame, digest, ct, ecosystemStore: store);
        return digest;
    }

    internal static async Task<EcosystemEnvironmentLock> ReadEcosystemAsync(string digest, string store,
        CancellationToken ct)
    {
        RequireDigest(digest);
        byte[] frame = await ManagedToolchainWire.ReadBoundedAsync(EcosystemManifestPath(digest, store), ct);
        return BinaryEcosystemEnvironmentLock.Identity(frame) == digest
            ? BinaryEcosystemEnvironmentLock.Decode(frame)
            : throw new InvalidDataException("Ecosystem environment lock differs from the requested identity.");
    }

    private static string EcosystemManifestPath(string digest, string store) =>
        CheckedManifestPath(store, digest + ".ecosystem.capnp");

    private static string ManifestPath(string digest, bool binary, bool native = false, string? store = null) =>
        CheckedManifestPath(store ?? ManagedToolStore.GetRoot(),
            digest + (native ? ".native.capnp" : binary ? ".capnp" : ".json"));

    private static string CheckedManifestPath(string store, string file)
    {
        string directory = Path.Combine(store, "manifests");
        ManagedToolStore.CheckDirectoryPath(directory);
        string path = Path.Combine(directory, file);
        ManagedToolStore.RejectLink(new FileInfo(path));
        return path;
    }
}