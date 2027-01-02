using CMakeWorkflow.Application;
using CMakeWorkflow.Framework;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using GenericHost = Microsoft.Extensions.Hosting.Host;

namespace CMakeWorkflow.Commands;

/// <summary>The CLI composition root; the process entry point owns command cancellation and exit codes.</summary>
internal static class CliApplication
{
    internal static HostApplicationBuilder CreateBuilder(bool includeBroker)
    {
        HostApplicationBuilder builder = GenericHost.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            Args = []
        });
        IApplicationModule[] modules =
        [
            new CliCommandModule(), new TrustedPluginModule(), new WorkflowScriptModule(), new ArtifactStoreModule(), new PipelineStorageModule(), new DeploymentStorageModule(), new WorkspaceAuthorityModule(), new ToolingPlatformModule(), new ToolingCliModule(), new CMakeCliModule(),
            new NodeCliModule(), new DotNetCliModule(), new DockerCliModule(),
            new WorkflowCliModule(), new WorkspaceCliModule(), new ProfileCliModule(),
            new CampaignCliModule(), new HistoryCliModule(), new PipelineCliModule(),
            new RemoteCliModule(), new ScriptingCliModule(), new HostCliModule()
        ];
        // ServiceHub is an optional application adapter, not a prerequisite
        // for independent tooling and workflow CLI commands. The inventory
        // command composes the complete graph, including its own adapter.
        _ = ApplicationComposition.Configure(builder, includeBroker ? [.. modules, new ComponentBrokerModule()] : modules);
        return builder;
    }

    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        if (HostCliModule.IsServingInvocation(args))
        {
            return await HostCliModule.ExecuteAsync(args[1..], ct);
        }

        using IHost host = CreateBuilder(args is ["framework", ..]).Build();
        CliRoute? route = host.Services.GetRequiredService<CliCommandCatalog>().Find(args);
        if (route is null)
        {
            return CliUsage.Write();
        }

        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await route.InvokeAsync(scope.ServiceProvider, args, ct);
    }
}
