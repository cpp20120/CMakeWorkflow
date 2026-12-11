using System.Collections.Immutable;

namespace CMakeWorkflow.Node.Tooling;

internal static class VsCodeDistributionCatalog
{
    internal const string Revision = "vscode-microsoft-linux-x64-v1";

    internal static ImmutableArray<VsCodeDistribution> Releases { get; } =
    [
        new(VsCodeChannel.Stable, "1.107.1", "994fd12f8d3a5aa16f17d42c041e5809167e845a",
            new("vscode-stable", "1.107.1", "linux-x64",
                "https://vscode.download.prss.microsoft.com/dbazure/download/stable/994fd12f8d3a5aa16f17d42c041e5809167e845a/code-stable-x64-1765982345.tar.gz",
                "a9a19e20dd09c61ec1af7d67d9dec2455004d0fbd35120fe1d24588c123f9474",
                "b84b29049244e78cb13412ccbae78c10994bb6553bb479482996f9363ee6df21", "VSCode-linux-x64"), "code"),
        new(VsCodeChannel.Insiders, "1.151.0-insider", "20d998eddb6e754209acfd380463fa0567ac93c2",
            new("vscode-insiders", "1.151.0-insider", "linux-x64",
                "https://vscode.download.prss.microsoft.com/dbazure/download/insider/20d998eddb6e754209acfd380463fa0567ac93c2/code-insider-x64-1796981203.tar.gz",
                "63e8188ce5554b5748190e4949feab2aba661f1b460bb80c5a5cb4118af072d4",
                "599fc0ee7c99f79c00150063fa8605d66969047295be1eda85ccd5c697cbd7a4", "VSCode-linux-x64"),
            "code-insiders", 1024L * 1024 * 1024)
    ];
}
