using System.Collections.Immutable;

namespace CMakeWorkflow.DotNet.Tooling;

public sealed record DotNetWorkloadPack(string PackageId, string Version, string Source, string Sha256);

public sealed record DotNetSdkWorkload(
    string Id,
    string SdkVersion,
    string HostRid,
    string WorkloadSet,
    string ManifestVersion,
    string TreeSha256,
    ImmutableArray<DotNetWorkloadPack> Packs)
{
    private const string WasiPackVersion = "10.0.16";

    private static readonly DotNetSdkWorkload Wasi = new("wasi-experimental", "10.0.405", "linux-x64",
        "10.0.400-manifests.66f4e42f", "10.0.116/10.0.100",
        "fd17a60e89ea135ea49c63405a99af66a6deffa4c1874ba72219303db81f5073",
        [
            Package("microsoft.net.runtime.monoaotcompiler.task",
                "76f7cf220b4fb322198b3ad694bcfa82547d207537b88f4f9b0b576c5c9dc5aa"),
            Package("microsoft.net.runtime.monotargets.sdk",
                "af2d63c20a3a4c0e7e50f070453cb0dffb61330b138614352cc8a8825d4b4f98"),
            Package("microsoft.net.runtime.webassembly.templates.net10",
                "ffd9845f6c3de34b1a3956e00cd7d4e9754376012f61f2dffcff601b7eac40bd"),
            Package("microsoft.net.runtime.webassembly.wasi.sdk",
                "af3101362ac17c39a8f72f7d20f85da7fe5bf6c5c692497941cc31bddb03de50"),
            Package("microsoft.netcore.app.runtime.aot.linux-x64.cross.wasi-wasm",
                "d185c0f8ab88d2a08a61fcfeb9f7e7370b2ed870599562841004ed498b94e08b"),
            Package("microsoft.netcore.app.runtime.mono.wasi-wasm",
                "6f6ce3b48eb713b6a2b49684ff906c0dc2665369c8e2fb5a7fb8e4ca0efa7c69")
        ]);

    internal string Identity => Id + "-" + TreeSha256;

    internal static DotNetSdkWorkload? Select(string id, string sdkVersion, string hostRid, bool locked = false) =>
        id == (locked ? Wasi.Identity : Wasi.Id) && sdkVersion == Wasi.SdkVersion && hostRid == Wasi.HostRid
            ? Wasi
            : null;

    private static DotNetWorkloadPack Package(string id, string sha256) => new(id, WasiPackVersion,
        $"https://api.nuget.org/v3-flatcontainer/{id}/{WasiPackVersion}/{id}.{WasiPackVersion}.nupkg", sha256);
}