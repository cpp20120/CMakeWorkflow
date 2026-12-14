namespace CMakeWorkflow.Tooling.Tools;

internal static class PortableReleases
{
    internal static ToolchainHost Windows { get; } = new("windows", "x64");
    internal static ToolchainTarget WindowsTarget { get; } = new("windows", "x64", "msvc", "x86_64-pc-windows-msvc");

    internal static IEnumerable<ManagedComponent> Components()
    {
        foreach (ToolchainHost host in new[] { Windows, new("macos", "arm64"), new("macos", "x64") })
        {
            bool windows = host == Windows;
            string platform = ManagedComponentCatalog.Rid(host);
            string cmake = windows ? "cmake-4.1.2-windows-x86_64" : "cmake-4.1.2-macos-universal";
            string bin = windows ? "bin" : "CMake.app/Contents/bin";
            string suffix = windows ? ".exe" : "";
            yield return new(new("cmake", "4.1.2", platform,
                    $"https://github.com/Kitware/CMake/releases/download/v4.1.2/{cmake}{(windows ? ".zip" : ".tar.gz")}",
                    windows
                        ? "82730741149681597510a4bc7095da1460b472dac24eaf9c23ad7440f47753ab"
                        : "3be85f5b999e327b1ac7d804cbc9acd767059e9f603c42ec2765f6ab68fbd367",
                    windows
                        ? "526e31d7ddac68bdae41ff7060db81dd8ce0fc8c25aa0127575ea028455ce69a"
                        : "3e138f8cb9bdb6f7d00be5506625688e1228927fa978ae793570790bf06d8b4a", cmake),
                ComponentKind.BuildTools, host, [], windows ? ComponentArchive.ZipTree : ComponentArchive.TarGzip,
                ["cmake", "ctest", "cpack"], [$"{bin}/cmake{suffix}", $"{bin}/ctest{suffix}", $"{bin}/cpack{suffix}"],
                [], [], BinDirectory: bin, AllowLinks: !windows);
            yield return new(new("ninja", "1.13.1", platform,
                    "https://github.com/ninja-build/ninja/releases/download/v1.13.1/" +
                    (windows ? "ninja-win.zip" : "ninja-mac.zip"),
                    windows
                        ? "26a40fa8595694dec2fad4911e62d29e10525d2133c9a4230b66397774ae25bf"
                        : "da7797794153629aca5570ef7c813342d0be214ba84632af886856e8f0063dd9",
                    windows
                        ? "874892fab41b49ba78671de04b4fb88d33f349d9856ebfe65a559149f34e417d"
                        : "7b1b3b0e6da3414bbe5caeaa0a5c9f083f43a56d3d4b1752655c6f256a923c2d", null),
                ComponentKind.BuildTools, host, [], ComponentArchive.ZipExecutable,
                ["ninja"], [$"bin/ninja{suffix}"], [], []);
            yield return new(new("vcpkg", "2025-12-05", platform,
                    "https://github.com/microsoft/vcpkg-tool/releases/download/2025-12-05/" +
                    (windows ? "vcpkg.exe" : "vcpkg-macos"),
                    windows
                        ? "37f05505d35081bd0c89d52bb4a2038cc2dcececddd2aaefc8af7ae6912e698c"
                        : "68c88066a990eaefeb2cc606719b62c265de69904a5b19e953309c175c4b56d4",
                    windows
                        ? "3c21c9c83adac9d9533ff87bff1dcf8883e8f2f01471e2b412c9fa9742e6b139"
                        : "7063ddd5ed03bb3bcc9b4ae7c965cfc59cd4efee38eb98ef724343cb7efd3fca", null),
                ComponentKind.DependencyProvider, host, [], ComponentArchive.RawExecutable,
                ["vcpkg"], [$"bin/vcpkg{suffix}"], [new("vcpkg-registry", ManagedReleases.VcpkgCommit)], ["git"]);
            string llvmPlatform = windows ? "Win" : host.Architecture == "arm64" ? "Mac_arm64" : "Mac";
            string[] llvmTools = windows
                ? ["clang-cl", "lld-link", "llvm-ml", "llvm-pdbutil"]
                : ["clang", "clang++", "ld64.lld", "llvm-ar"];
            yield return new(new("llvm", "21.0.0", platform,
                    $"https://commondatastorage.googleapis.com/chromium-browser-clang/{llvmPlatform}/clang-llvmorg-21-init-11777-gfd3fecfc-1.tar.xz",
                    llvmPlatform switch
                    {
                        "Win" => "39e17b8282b9f1e3cbc6b22d3144696728c867f3ae66694b0125c3ed60755401",
                        "Mac" => "3d83bd33ae0a0331ba8e23340023ae05174128503d94116cd8a855913fca88c7",
                        _ => "2d5660c50637a7ee6e5501525e7588bb255cdfd48e792b12b86ae7113c31b8ae"
                    },
                    llvmPlatform switch
                    {
                        "Win" => "517d757e37c2752bbef95e897617999be156ae47213ee65bbe86e6ddfb8812c2",
                        "Mac" => "7676c6b49dd8093bbf78a19733f91bc866bb7b60f9496a87ba2bc353ca280087",
                        _ => "088bab464b26cd10ec11dba57b26556f56349aaf821155097125f704d7bc4acb"
                    }, ""),
                ComponentKind.Compiler, host,
                windows
                    ? [WindowsTarget]
                    :
                    [
                        new("macos", "arm64", "darwin", "arm64-apple-darwin"),
                        new("macos", "x64", "darwin", "x86_64-apple-darwin")
                    ],
                ComponentArchive.TarXz, llvmTools, [.. llvmTools.Select(tool => $"bin/{tool}{suffix}")],
                [], []);
            yield return new(ManagedReleases.VcpkgRegistry with
            {
                Platform = platform,
                TreeSha256 = windows
                    ? "353f24539888d9ccc5016d5128a475bd6a13da0acffd6bdc220636fa88cea7b4"
                    : ManagedReleases.VcpkgRegistry.TreeSha256
            }, ComponentKind.Registry, host, [], ComponentArchive.TarGzip, ["vcpkg-registry"], [], [], ["git"]);
        }

        yield return WindowsSdkPackage("windows-sdk-headers", "microsoft.windows.sdk.cpp",
            "cea18bcdb33096a94e441a8fdf2db138e356b020a1b5f27d6ddfea1bcec48eb2",
            "b991603b2dba4d940063731c95c5027f104f6389d2113cc2e45896cae09b089b", []);
        yield return WindowsSdkPackage("windows-sdk", "microsoft.windows.sdk.cpp.x64",
            "5d6f15177ff6a8bf7d8ac67b4cf204376fa0d6a09c103bb9e7d6250c4ec8a4b1",
            "ce54f88305427c444de7f63db2022a4b22825856842ebdd1e68355112cb9125a",
            [new("windows-sdk-headers", WindowsSdkLayout.PackageVersion)]);
    }

    private static ManagedComponent WindowsSdkPackage(string id, string package, string archive, string tree,
        ComponentRequirement[] requirements) =>
        new(new(id, WindowsSdkLayout.PackageVersion, "win-x64",
                $"https://api.nuget.org/v3-flatcontainer/{package}/{WindowsSdkLayout.PackageVersion}/{package}.{WindowsSdkLayout.PackageVersion}.nupkg",
                archive, tree, null), ComponentKind.PlatformSdk, Windows, [WindowsTarget], ComponentArchive.NuGet,
            [id], [], requirements, [], "windows-sdk-nuget", ProfileDefault: false);
}