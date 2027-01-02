using System.Security.Cryptography;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace Sample.MixedWorkflowProvider;

public sealed class MixedModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("sample.mixed", new Version(1, 0), new Version(1, 0), []);
    public void Configure(IHostApplicationBuilder builder) => builder.Services.AddKeyedScoped<IApplicationCommand<TextCommandRequest, DockerWorkflowDefinition>>(
        "sample.mixed.compose", (_, _) => new MixedProvider());

    private sealed class MixedProvider : IApplicationCommand<TextCommandRequest, DockerWorkflowDefinition>
    {
        public ApplicationCommandDescriptor Descriptor { get; } = new("sample.mixed.compose", new Version(1, 0), "Compose a mixed native/managed/Node/Docker workflow");
        public Task<DockerWorkflowDefinition> ExecuteAsync(TextCommandRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Arguments.Count != 3) throw new ArgumentException("Expected WORKSPACE NODE_LOCK SDK_LOCK");
            string root = Path.GetFullPath(request.Arguments[0]);
            string nodeLock = request.Arguments[1];
            string sdkLock = request.Arguments[2];
            NodeExecutionInput Input(string path) =>
                new(path, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, path)))));
            DockerExecutionSpec Compose(DockerOperationKind kind) => new(kind) { Compose = new() };
            return Task.FromResult(new DockerWorkflowDefinition([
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
            ]));
        }
    }
}
