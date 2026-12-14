using System.Collections.Immutable;
using CMakeWorkflow.Node.ProjectModel;

namespace CMakeWorkflow.Node.Tooling;

/// <summary>Exact official Node.js distributions and npm registry packages admitted for provisioning.</summary>
internal static class NodeReleaseCatalog
{
    internal const string Revision = "node-official-registry-2026-01-r1";
    private const string RuntimeVersion = "24.13.0";
    private const string BundledNpmVersion = "11.6.2";
    private const string BaseUrl = "https://nodejs.org/dist/v" + RuntimeVersion + "/";

    // Archive hashes come from the release's SHASUMS256.txt. Tree hashes are produced by
    // ManagedToolStore after extraction of these exact archives.
    internal static ImmutableArray<NodeRuntimeDistribution> Runtimes { get; } =
    [
        Runtime("darwin-arm64.tar.gz", "osx-arm64",
            "d595961e563fcae057d4a0fb992f175a54d97fcc4a14dc2d474d92ddeea3b9f8",
            "b12397ef1a598e5bfe422bd8b17b9811b0b3c647185deb307a38021367681b2b"),
        Runtime("darwin-x64.tar.gz", "osx-x64",
            "6f03c1b48ddbe1b129a6f8038be08e0899f05f17185b4d3e4350180ab669a7f3",
            "435f9eba84278bcb49f197e2faf10cbfef50ef95e9f0b6644fefa6d48b4d18d5"),
        Runtime("linux-arm64.tar.gz", "linux-arm64",
            "0f6d40b94c6a2eb6b4c240ffc8b9fd3ada7ab044c177dd413c06e1ef9a63f081",
            "d4fc4d58dd186b79b8e19a6d494335ad21a23c065cdfdd395144588bc2508dd2"),
        Runtime("linux-x64.tar.gz", "linux-x64",
            "6223aad1a81f9d1e7b682c59d12e2de233f7b4c37475cd40d1c89c42b737ffa8",
            "19bc1e07cc362d4ac41c556b235b476237ba8f73a269fa8a2bdda224392ab7e8"),
        Runtime("win-arm64.zip", "win-arm64",
            "92b9f9b0c0c123e11e4afc535f0ec19cd987465eea506427553a49971364158a",
            "4596548ed081fca87b28517f565e00ad34b545b3aa5796849c002c8a6b569b01"),
        Runtime("win-x64.zip", "win-x64",
            "ca2742695be8de44027d71b3f53a4bdb36009b95575fe1ae6f7f0b5ce091cb88",
            "fbfc366088a9eee399fe33fd97413c8d47b694855a0da49e57b08a783c37295f"),
    ];

    internal static ImmutableArray<NodeManagerDistribution> Managers(NodeRuntimeDistribution runtime)
    {
        string rid = runtime.Distribution.Platform;
        bool windows = rid.StartsWith("win-", StringComparison.Ordinal);
        return
        [
            new(NodePackageManager.Npm, NodeManagerFlavor.BundledNpm, runtime.BundledNpmVersion,
                runtime.BundledNpmEntryPoint, null, "*", null),
            Manager(NodePackageManager.Npm, NodeManagerFlavor.Npm, "npm", "11.8.0",
                "bin/npm-cli.js", "^20.17.0 || >=22.9.0", "https://registry.npmjs.org/npm/-/npm-11.8.0.tgz",
                "5a219dd7d4e71d7d289ed45097182cedaf93370223b143108f6dcb8eccac1375",
                windows
                    ? "77b8529b9ce773aaff3b48d7f56026b345c4fc2ab9793abd70184e23bae3c7b8"
                    : "e1370167d89dc000429f3a4cf9ebb3aa47e20ef80bf65f2395305d64d58d500a",
                "9f5f6c25e5be44629d907a3c482739c614b090a8505057d9685cd273e12c6172e34aa215d2d97bd9a0d8415bb356f7eb6f2b06c1d690b0d2cdcb9f09d7410149"),
            Manager(NodePackageManager.Pnpm, NodeManagerFlavor.Pnpm, "pnpm", "10.28.2",
                "bin/pnpm.cjs", ">=18.12", "https://registry.npmjs.org/pnpm/-/pnpm-10.28.2.tgz",
                "afa99b0b4b3d11c1dad2b472f9318ae2c78673829749ded527f89f09071479a7",
                windows
                    ? "735f714351254a92be7e62373fd65007207178be828e9c23deb43dc4bf5b97b2"
                    : "ec02d78e9fa57453bbd87dee09afa16d165c0a7b67be86fd91f50273c8fcd81d",
                "41872f037ad22f7348e3b1debbaf7e867cfd448f2726d9cf74c08f19507c31d2c8e7a11525b983febc2df640b5438dee6023ebb1f84ed43cc2d654d2bc326264"),
            Manager(NodePackageManager.Yarn, NodeManagerFlavor.YarnClassic, "yarn-classic", "1.22.22",
                "bin/yarn.js", ">=4.0.0", "https://registry.npmjs.org/yarn/-/yarn-1.22.22.tgz",
                "c17d3797fb9a9115bf375e31bfd30058cac6bc9c3b8807a3d8cb2094794b51ca",
                windows
                    ? "0e3f806c6f034fc8d0c83c90eb2f573687c520ac9d368804aeacf524e8f99512"
                    : "f3bce37b7b930305b2645418043e5dc2c352aaf6cb8ed23e3ba0475091ac0e18",
                "a6b2f7906b721bba3d67d4aff083df04dad64c399707841b7acf00f6b133b7ac24255f2652fa22ae3534329dc6180534e98d17432037ff6fd140556e2bb3137e"),
            Manager(NodePackageManager.Yarn, NodeManagerFlavor.YarnModern, "yarn-modern", "4.12.0",
                "bin/yarn.js", ">=18.12.0", "https://registry.npmjs.org/@yarnpkg/cli-dist/-/cli-dist-4.12.0.tgz",
                "c60829c8dbf2263e6c6be34c15ebb2830f67a267de4b7d646f4043680fe47a66",
                windows
                    ? "2a6f5ef241f8f10ab8892410f20562f4063731adadf6d8c4c1fff981aa0bc4c6"
                    : "df0e47ec2077a9015b4a17985929b9ad9bcee6ec48722ce687595d3d4ee2ac7e",
                "af40157e92945c86e06a3285634c163192f0668bbe0899adaadf98e4b4e299b3da03bf2cac8d129cb2484b88a43c4d66bfc6133d0ee6a9151da0307b5be9030c"),
        ];

        NodeManagerDistribution Manager(NodePackageManager kind, NodeManagerFlavor flavor, string id, string version,
            string entryPoint, string runtimeRange, string url, string archive, string tree, string integrity) =>
            new(kind, flavor, version, entryPoint, new(id, version, rid, url, archive, tree, "package"), runtimeRange,
                integrity);
    }

    private static NodeRuntimeDistribution Runtime(string asset, string rid, string archive, string tree)
    {
        bool windows = asset.EndsWith(".zip", StringComparison.Ordinal);
        string name = "node-v" + RuntimeVersion + "-" + asset;
        string root = name[..^(windows ? 4 : 7)];
        return new(new("node", RuntimeVersion, rid, BaseUrl + name, archive, tree, root),
            windows ? "node.exe" : "bin/node", BundledNpmVersion,
            windows ? "node_modules/npm/bin/npm-cli.js" : "lib/node_modules/npm/bin/npm-cli.js");
    }
}