using System.Collections.Immutable;
using System.Diagnostics;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Tooling.Tests;

internal static class NodeFoundationTests
{
    private static readonly Guid Workspace = new("148f86a7-3069-4ae3-8734-eb31dcd8cfa4");
    private static readonly string[] UnsupportedVersions = ["garbage", "lts/*", "node:24.13.0", ">=24 ||>< 26"];

    internal static async Task RunAsync(CancellationToken cancellationToken)
    {
        await VerifyMixedDiscoveryAsync(cancellationToken);
        await VerifyStandaloneAsync(cancellationToken);
        await VerifyMonoreposAsync(cancellationToken);
        await VerifyInvalidMetadataAsync(cancellationToken);
        VerifySemanticVersionsAndCatalog();
        await NodeProvisioningFaultTests.RunAsync(cancellationToken);
        Console.WriteLine("Node.js project model, catalog, and managed provisioning foundation passed.");
    }

    private static async Task VerifyMixedDiscoveryAsync(CancellationToken cancellationToken)
    {
        EcosystemWorkspace scope = Fixture("mixed");
        NodeEcosystemProvider node = new();
        CMakeEcosystemProvider cmake = new();
        EcosystemProviders providers = new(cmake, node);
        EcosystemDiscovery result = providers.Discover(scope, cancellationToken);
        Check(result.Workspace == Workspace && result.Projects.Select(project => project.Id).SequenceEqual(
                [new(Workspace, EcosystemId.NodeJs, "extension"), new(Workspace, EcosystemId.CMake, "native")]),
            "Mixed discovery must use one Workspace ID and independent provider project IDs.");
        Check(cmake.Capabilities.HasFlag(EcosystemCapabilities.TypedExecution) &&
              !node.Capabilities.HasFlag(EcosystemCapabilities.TypedExecution),
            "Typed execution capability is provider-owned.");
        await RejectAsync<ArgumentException>(() => Task.FromResult(new EcosystemProviders(node, node)));
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        await RejectAsync<OperationCanceledException>(() => node.InspectAsync(scope, canceled.Token));
    }

    private static async Task VerifyStandaloneAsync(CancellationToken cancellationToken)
    {
        EcosystemWorkspace scope = Fixture("standalone");
        NodeInspection result = await new NodeEcosystemProvider().InspectAsync(scope, cancellationToken);
        NodePackage pkg = result.Packages.Single();
        Check(
            result.Diagnostics.IsEmpty && pkg.Manifest is
            { Name: "cmwf-node-standalone", Private: true, ModuleType: NodeModuleKind.Module },
            "Standalone manifest and package flags.");
        Check(pkg.Manifest.Scripts.SequenceEqual([new("build", "node --check index.js"), new("test", "node --test")]),
            "Script inventory must preserve commands as data.");
        Check(pkg.Lockfiles.Single() is { FormatVersion: "3", Supported: true, Kind: NodeLockfileKind.Npm } npm &&
              npm.Owner == pkg.Project.Id && npm.Sha256 == await Core.CommandExecution.Sha256Async(
                  Path.Combine(scope.Root, "package-lock.json"), cancellationToken),
            "Lockfile content and owner evidence.");
        TypeScriptConfiguration ts = result.TypeScript.Single(item => item.Path == "tsconfig.json");
        Check(ts.Extends.SequenceEqual(["tsconfig.base.json"]) &&
              ts.Effective is { Module: "NodeNext", RootDirectory: ".", OutputDirectory: "dist", NoEmit: true },
            "JSONC, inheritance and directory rebasing.");
        TypeScriptConfiguration referenced = result.TypeScript.Single(item => item.Path == "tsconfig.test.json");
        Check(ts.References.SequenceEqual(["tsconfig.test.json"]) &&
              referenced.Effective is
              { Composite: true, NoEmit: false, Module: "NodeNext", OutputDirectory: "dist/test" },
            "Explicit project references discover their own configuration and options.");
        Check(
            pkg.Toolchain.Runtime.Select(item => item.Kind)
                .SequenceEqual([NodeVersionKind.Range, NodeVersionKind.Exact]),
            "Engine and exact version file should both constrain Node.js.");
    }

    private static async Task VerifyMonoreposAsync(CancellationToken cancellationToken)
    {
        EcosystemWorkspace scope = Fixture("monorepo");
        NodeEcosystemProvider provider = new();
        NodeInspection inspection = await provider.InspectAsync(scope, cancellationToken);
        NodeInspection repeated = await provider.InspectAsync(scope, cancellationToken);
        Check(inspection.Packages.Length == 9 && inspection.Packages.Select(pkg => pkg.Project.Id)
                  .SequenceEqual(repeated.Packages.Select(pkg => pkg.Project.Id)) &&
              inspection.PackageGraph.Edges.SequenceEqual(repeated.PackageGraph.Edges) &&
              inspection.Diagnostics.SequenceEqual(repeated.Diagnostics),
            "Monorepo inspection and graph ordering must be deterministic.");
        Check(
            inspection.PackageGraph.Cycles.Length == 3 &&
            inspection.PackageGraph.Cycles.All(cycle => cycle.Length == 2),
            "Dependency cycles are reported as three strongly connected components.");
        foreach (NodePackageManager manager in Enum.GetValues<NodePackageManager>())
        {
            string root = manager switch
            {
                NodePackageManager.Npm => "npm",
                NodePackageManager.Pnpm => "pnpm",
                NodePackageManager.Yarn => "yarn",
                _ => throw new UnreachableException()
            };
            NodePackage package = inspection.Packages.Single(pkg => pkg.Project.Id.Directory == root + "/packages/a");
            Check(package.WorkspaceRoot?.Directory == root && package.Toolchain.Manager == manager &&
                  package.Toolchain.PackageManager.Any(item => item.Source == root + "/package.json:packageManager"),
                root + " package membership and inherited manager pin.");
            NodeDependencyEdge[] edges =
                [.. inspection.PackageGraph.Edges.Where(edge => edge.Source == package.Project.Id)];
            Check(edges.Select(edge => edge.Declaration.Kind).SequenceEqual(Enum.GetValues<NodeDependencyKind>()),
                root + " preserves four dependency categories.");
            Check(edges[0].Binding == (manager == NodePackageManager.Npm
                      ? NodeDependencyBinding.WorkspaceCandidate
                      : NodeDependencyBinding.WorkspaceReference) &&
                  edges[0].Target?.Directory == root + "/packages/b" &&
                  edges.Skip(1).All(edge =>
                      edge.Binding == NodeDependencyBinding.ExternalDeclaration && edge.Target is null),
                root + " internal references and external declarations are distinguished.");
        }
    }

    private static async Task VerifyInvalidMetadataAsync(CancellationToken cancellationToken)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-node-model-");
        try
        {
            string root = Path.Combine(temp.FullName, "project");
            _ = Directory.CreateDirectory(root);
            await Write("package.json",
                                     /*lang=json,strict*/
                                     """{"name":"root","workspaces":["packages/*"],"packageManager":"npm@11.6.2","engines":{"node":"lts/*"},"dependencies":{"duplicate":"*","escape":"file:../outside"}}""");
            await Write("pnpm-lock.yaml", "lockfileVersion: '999.0'\n");
            await Write("package-lock.json", /*lang=json,strict*/ """{"lockfileVersion":3}""");
            await Write("tsconfig.json",
                                     /*lang=json,strict*/
                                     """{"extends":"./other.json","references":[{"path":"../outside"},{"path":"./missing"},{"path":"./ref-a.json"}]}""");
            await Write("other.json", /*lang=json,strict*/ """{"extends":"./tsconfig.json"}""");
            await Write("ref-a.json", /*lang=json,strict*/ """{"references":[{"path":"./ref-b.json"}]}""");
            await Write("ref-b.json", /*lang=json,strict*/ """{"references":[{"path":"./ref-a.json"}]}""");
            await Write("packages/a/package.json", /*lang=json,strict*/ """{"name":"duplicate","version":"1.0.0"}""");
            await Write("packages/b/package.json",
                                     /*lang=json,strict*/
                                     """{"name":"duplicate","version":"1.0.0","engines":{"node":"<22"}}""");
            await Write("packages/b/.nvmrc", ">=24 <25\n");
            await Write("packages/c/package.json", /*lang=json,strict*/ """{"name":"invalid","name":"duplicate"}""");
            await Write("node_modules/ignored/package.json", /*lang=json,strict*/ """{"name":"ignored"}""");
            await Write("dist/ignored/package.json", /*lang=json,strict*/ """{"name":"ignored"}""");
            string outside = Path.Combine(temp.FullName, "outside");
            _ = Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "package.json"), /*lang=json,strict*/ """{"name":"outside"}""",
                cancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                _ = Directory.CreateSymbolicLink(Path.Combine(root, "loop"), root);
                _ = Directory.CreateSymbolicLink(Path.Combine(root, "outside"), outside);
            }

            NodeInspection result =
                await new NodeEcosystemProvider().InspectAsync(new(Workspace, root), cancellationToken);
            string[] codes = [.. result.Diagnostics.Select(item => item.Code)];
            Check(
                result.Packages.Length == 3 &&
                !result.Packages.Any(item => item.Manifest.Name is "ignored" or "outside"),
                "Malformed manifests, generated directories and outside roots are excluded.");
            string[] expected =
            [
                "invalid-package-manifest", "unsupported-version-expression", "conflicting-package-managers",
                "conflicting-lockfiles", "unsupported-lockfile", "duplicate-package-name", "dependency-ambiguous",
                "dependency-unresolved", "conflicting-version-requirements", "typescript-cycle",
                "typescript-reference-cycle",
                "invalid-typescript-reference"
            ];
            Check(expected.All(codes.Contains),
                "Adversarial inputs must report explicit diagnostics: " + string.Join(", ", codes));
            Check(result.TypeScript.Where(item => item.Path is "tsconfig.json" or "other.json")
                      .All(item => item.Effective is null) &&
                  result.TypeScript.Where(item => item.Path is "ref-a.json" or "ref-b.json")
                      .All(item => item.Effective is not null),
                "Inheritance cycles affect compiler options, while reference cycles are diagnosed independently.");
            if (!OperatingSystem.IsWindows())
            {
                Check(codes.Count(code => code == "filesystem-link") == 2,
                    "Directory symlink loop and escape are diagnosed.");
            }

            async Task Write(string relative, string value)
            {
                string path = Path.Combine(root, relative);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, value, cancellationToken);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void VerifySemanticVersionsAndCatalog()
    {
        Check(NodeVersions.Matches(NodeVersions.Parse("1.2 - 1.10 || ^2.3.4", "fixture"), "1.9.0") &&
              NodeVersions.Matches(NodeVersions.Parse("~2.10.0", "fixture"), "2.10.9") &&
              !NodeVersions.Matches(NodeVersions.Parse("^0.2.3", "fixture"), "0.3.0") &&
              !NodeVersions.Matches(NodeVersions.Parse(">=24.0.0", "fixture"), "25.0.0-rc.1") &&
              !NodeVersions.Matches(NodeVersions.Parse("24.13.0+local", "fixture"), "24.13.0") &&
              NodeVersions.Matches(NodeVersions.Parse(">=25.0.0-rc.1 <25.0.0", "fixture"), "25.0.0-rc.2") &&
              UnsupportedVersions.All(value =>
                  NodeVersions.Parse(value, "fixture").Kind == NodeVersionKind.Unsupported),
            "npm ranges must support numeric comparisons, unions, wildcards, caret, tilde and prerelease semantics.");

        string[] platforms = ["linux-x64", "linux-arm64", "win-x64", "win-arm64", "osx-x64", "osx-arm64"];
        ImmutableArray<NodeRuntimeDistribution> runtimes = NodeReleaseCatalog.Runtimes;
        Check(
            platforms.Order(StringComparer.Ordinal)
                .SequenceEqual(runtimes.Select(item => item.Distribution.Platform).Order(StringComparer.Ordinal)),
            "The release catalog pins x64 and arm64 for Linux, Windows and macOS.");
        foreach (NodeRuntimeDistribution runtime in runtimes)
        {
            bool windows = runtime.Distribution.Platform.StartsWith("win-", StringComparison.Ordinal);
            Check(runtime.Executable == (windows ? "node.exe" : "bin/node") &&
                  runtime.Distribution.Source.EndsWith(windows ? ".zip" : ".tar.gz", StringComparison.Ordinal) &&
                  NodeReleaseCatalog.Managers(runtime).Select(item => item.Flavor)
                      .SequenceEqual(Enum.GetValues<NodeManagerFlavor>()),
                runtime.Distribution.Platform + " selects platform layout and admits all package manager flavors.");
        }
    }

    private static EcosystemWorkspace Fixture(string relative) => new(Workspace,
        Path.Combine(AppContext.BaseDirectory, "node-ecosystems", relative));

    internal static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new UnreachableException(message);
        }
    }

    internal static async Task RejectAsync<TError>(Func<Task> operation) where TError : Exception
    {
        try
        {
            await operation();
            throw new UnreachableException("Expected " + typeof(TError).Name + ".");
        }
        catch (TError)
        {
        }
    }
}