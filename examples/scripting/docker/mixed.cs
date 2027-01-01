#:project ../../../src/CMakeWorkflow.Scripting/CMakeWorkflow.Scripting.csproj
#:project ../../../src/CMakeWorkflow.Node.Tooling/CMakeWorkflow.Node.Tooling.csproj
#:project ../../../src/CMakeWorkflow.DotNet.Tooling/CMakeWorkflow.DotNet.Tooling.csproj
using System.Security.Cryptography;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Node.Tooling;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Scripting;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

if (args is not ([_, "--provision"] or [_, _, _]))
{
    throw new ArgumentException("Expected WORKSPACE --provision or WORKSPACE NODE_LOCK SDK_LOCK");
}

string root = Path.GetFullPath(args[0]);
string nodeLock;
string sdkLock;
if (args.Length == 2)
{
    using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(20));
    NodeToolchainService node = new();
    NodeToolchainRequirements requirements = new(NodePackageManager.Npm, "package.json",
        [new(NodeVersionKind.Range, "24.x", "package.json")], [], []);
    NodeToolchainResolution selection = await node.ResolveAsync(requirements, null, deadline.Token);
    nodeLock = (await node.ProvisionAsync(requirements, selection.SelectionSha256 ??
        throw new InvalidOperationException("No compatible Node.js runtime."), null, deadline.Token)).LockSha256;
    DotNetToolchainService dotnet = new();
    DotNetToolchainRequirements sdk = new("10.0.405", root);
    DotNetToolchainResolution approval = await dotnet.ResolveAsync(sdk, null, deadline.Token);
    sdkLock = (await dotnet.ProvisionAsync(sdk, approval.SelectionSha256 ??
        throw new InvalidOperationException("No compatible .NET SDK."), null, deadline.Token)).LockSha256;
}
else
{
    nodeLock = args[1];
    sdkLock = args[2];
}

NodeExecutionInput Input(string path) =>
    new(path, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, path)))));
DockerExecutionSpec Compose(DockerOperationKind kind) => new(kind) { Compose = new() };
WorkflowManifest graph = Workflow.Define("mixed", ".").ComposeDocker([
    new("cmake") { CMakeBuildDirectory = "build" },
    new("managed")
    {
        DotNet = new("net/Build.proj", sdkLock, DotNetOperationKind.MsBuild)
        {
            Targets = ["Build"],
            Inputs = [Input("net/Build.proj")],
            Artifacts = [new("managed", "net/managed.txt")]
        }
    },
    new("js")
    {
        Node = new("js", nodeLock, NodeOperationKind.EntryPoint)
        {
            Entry = "build.mjs",
            Inputs = [Input("js/package.json"), Input("js/build.mjs")],
            Artifacts = [new("bundle", "js/bundle.js")]
        }
    },
    new("up") { Docker = Compose(ComposeUp), Dependencies = ["cmake", "managed", "js"], TimeoutSeconds = 120 },
    new("ready") { Docker = Compose(ComposeReady), Dependencies = ["up"], TimeoutSeconds = 45 },
    new("integration")
    {
        Docker = Compose(ComposeExec) with { Service = "probe" },
        Arguments = ["wc", "-c", "/out/native/native", "/out/net/managed.txt", "/out/js/bundle.js"],
        Dependencies = ["ready"]
    },
    new("collect") { Docker = Compose(ComposeLogs), Dependencies = ["integration"] },
    new("down") { Docker = Compose(ComposeDown) with { AuthorizeRemoval = true }, Dependencies = ["collect"] }
], "down");
string destination = Path.Combine(root, "mixed.json");
await using FileStream file = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
await file.WriteAsync(graph.CopyBytes());
Console.WriteLine(destination);
