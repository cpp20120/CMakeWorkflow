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
    internal static HostApplicationBuilder CreateBuilder()
    {
        HostApplicationBuilder builder = GenericHost.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            Args = []
        });
        IApplicationModule[] modules =
        [
            new CliCommandModule(), new ToolingPlatformModule(), new ToolingCliModule(), new CMakeCliModule(),
            new NodeCliModule(), new DotNetCliModule(), new DockerCliModule(),
            new WorkflowCliModule(), new WorkspaceCliModule(), new ProfileCliModule(),
            new CampaignCliModule(), new HistoryCliModule(), new PipelineCliModule(),
            new RemoteCliModule(), new ScriptingCliModule(), new HostCliModule(), new ComponentBrokerModule()
        ];
        _ = ApplicationComposition.Configure(builder, modules);
        return builder;
    }

    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        using IHost host = CreateBuilder().Build();
        CliRoute? route = host.Services.GetRequiredService<CliCommandCatalog>().Find(args);
        if (route is null)
        {
            return CliUsage.Write();
        }

        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await route.InvokeAsync(scope.ServiceProvider, args, ct);
    }
}
