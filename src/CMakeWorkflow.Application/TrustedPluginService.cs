using System.Reflection;
using System.Text.Json;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Core.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Application;

public sealed record PluginDiscoveryRequest(IReadOnlyList<string> Assemblies);
public sealed record PluginInvocationRequest(string ModuleId, string CommandId, Version MinimumVersion,
    IReadOnlyList<string> Assemblies, TextCommandRequest Request);
public sealed record PluginWorkflowRequest(string ModuleId, string ProviderId, Version MinimumVersion,
    IReadOnlyList<string> Assemblies, TextCommandRequest Request, string OutputPath);
public sealed record LegacyAuthoringRequest(string Assembly, string OutputPath);
public sealed record AuthoredWorkflowArtifact(string Path, string Sha256);

/// <summary>Trusted controller-side plugin discovery, scoped invocation and workflow authoring.</summary>
/// <remarks>Only explicitly trusted managed assemblies may be activated; collectible ALC is not a security sandbox.
/// The caller controls the destination and owns the underlying filesystem authority. No operation launches workflow nodes.</remarks>
public interface ITrustedPluginService
{
    Task<IReadOnlyList<ModuleDescriptor>> DiscoverAsync(PluginDiscoveryRequest request, CancellationToken ct = default);
    Task<TextCommandResult> InvokeAsync(PluginInvocationRequest request, CancellationToken ct = default);
    Task<AuthoredWorkflowArtifact> AuthorJsonAsync(LegacyAuthoringRequest request, CancellationToken ct = default);
    Task<AuthoredWorkflowArtifact> ComposeBinaryAsync(PluginWorkflowRequest request, CancellationToken ct = default);
}

internal sealed class TrustedPluginService : ITrustedPluginService
{
    public Task<IReadOnlyList<ModuleDescriptor>> DiscoverAsync(PluginDiscoveryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(request.Assemblies, []);
        return Task.FromResult<IReadOnlyList<ModuleDescriptor>>(catalog.Graph.Ordered);
    }

    public Task<TextCommandResult> InvokeAsync(PluginInvocationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(request.Assemblies, []);
        return PluginCommandInvocation.InvokeAsync(catalog, request.ModuleId, request.CommandId, request.MinimumVersion,
            request.Request, ct);
    }

    public async Task<AuthoredWorkflowArtifact> AuthorJsonAsync(LegacyAuthoringRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string path = Path.GetFullPath(request.OutputPath);
        DockerWorkflowDefinition graph;
        try
        {
            graph = await PluginLoader.CreateAsync<DockerWorkflowDefinition>(request.Assembly, ct);
        }
        catch (Exception error) when (error is BadImageFormatException or ReflectionTypeLoadException
            or TargetInvocationException or MissingMethodException or TypeLoadException)
        {
            throw new InvalidDataException($"Cannot load authoring plugin: {error.Message}", error);
        }

        // Preserve the existing explicitly requested external authoring JSON format;
        // it does not become an internal transport or durable representation.
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(graph, DockerWorkflowJson.Default.DockerWorkflowDefinition);
        _ = ProcessWorkflowDomain.ReadPlan(bytes, new(Path.GetDirectoryName(path)!));
        ct.ThrowIfCancellationRequested();
        await using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes, ct);
        return new(path, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
    }

    public async Task<AuthoredWorkflowArtifact> ComposeBinaryAsync(PluginWorkflowRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(request.Assemblies, [typeof(DockerWorkflowDefinition).Assembly]);
        string moduleId = request.ModuleId;
        string providerId = request.ProviderId;
        DockerWorkflowDefinition? graph = null;
        await using (PluginModuleSession session = await catalog.ActivateAsync(moduleId, ct))
        {
            await session.InvokeKeyedAsync<IApplicationCommand<TextCommandRequest, DockerWorkflowDefinition>>(moduleId, providerId,
                async (command, cancellation) =>
                {
                    ApplicationCommandDescriptor descriptor = command.Descriptor;
                    if (descriptor.Id != providerId || descriptor.Version.Major != request.MinimumVersion.Major || descriptor.Version < request.MinimumVersion)
                    {
                        throw new InvalidOperationException("Incompatible workflow provider version or identity.");
                    }

                    graph = await command.ExecuteAsync(request.Request, cancellation);
                }, ct);
        }

        string destination = Path.GetFullPath(request.OutputPath);
        ProcessWorkflowManifest plan = ProcessWorkflowDomain.ValidatePlan(ProcessWorkflowDomain.FromDockerDefinition(
            graph ?? throw new InvalidDataException("Plugin returned no workflow graph.")), new WorkspaceReadPaths(Path.GetDirectoryName(destination)!));
        string hash = await WorkflowArtifactWriter.PublishFrameAsync(NativeProcessInput.EncodeDockerSubmission(plan), destination, ct);
        return new(destination, hash);
    }
}

/// <summary>Registers the managed trusted-plugin application service in standard DI.</summary>
public sealed class TrustedPluginModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("cmwf.application.plugins", new Version(1, 0), new Version(1, 0), []);
    public void Configure(IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.Services.AddScoped<ITrustedPluginService, TrustedPluginService>();
    }
}
