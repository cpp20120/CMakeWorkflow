using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Application;
using CMakeWorkflow.Campaigns;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;
using CMakeWorkflow.Profiling.Workflows;
using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.History;
using CMakeWorkflow.Host;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Node.Tooling;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Tooling;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Commands;

// Functional capabilities, not one module per project. These static modules
// register actual command invocations, and the ecosystem providers used by
// the workspace discovery path. Provider construction is standard DI.
internal abstract class CliModule(string id, params string[] dependencies) : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new(id, new Version(1, 0), new Version(1, 0),
        [new(CliCommandModule.Metadata.Id, CliCommandModule.Metadata.Version),
            .. dependencies.Select(dependency => new ModuleDependency(dependency, new Version(1, 0)))]);

    public void Configure(IHostApplicationBuilder builder) => Register(builder.Services);
    protected abstract void Register(IServiceCollection services);
}

internal sealed class ToolingCliModule() : CliModule("cmwf.cli.tooling", ToolingPlatformModule.Metadata.Id)
{
    protected override void Register(IServiceCollection services)
    {
        _ = services.AddSingleton<IWorkflowToolchainProvider>(scope => new WorkflowToolchainProvider(scope.GetServices<IWorkflowToolchainProfileProvider>()));
        services.AddRoute("kit", KitCommand.ExecuteAsync);
        services.AddRoute("env", EnvironmentCommand.ExecuteAsync);
        services.AddRoute("tooling", (scope, args, ct) =>
            ToolingCommand.ExecuteWithInstallerAsync(args, scope.GetRequiredService<VerifiedCMakeInstaller>, null, null, ct));
        services.AddRoute("tooling provision", (scope, args, ct) =>
            ToolingCommand.ExecuteWithInstallerAsync(["provision", .. args], scope.GetRequiredService<VerifiedCMakeInstaller>,
                scope.GetServices<IProvisioningProvider>(), scope.GetServices<ProvisioningCandidate>(), ct));
        services.AddRoute("setup", (scope, args, ct) =>
            ToolingCommand.ExecuteWithInstallerAsync(["setup", .. args], scope.GetRequiredService<VerifiedCMakeInstaller>, null, null, ct));
    }
}

internal sealed class CMakeCliModule() : CliModule("cmwf.cli.cmake", "cmwf.cli.tooling")
{
    protected override void Register(IServiceCollection services)
    {
        _ = services.AddSingleton<IEcosystemProvider, CMakeEcosystemProvider>();
        foreach (string command in new[] { "new", "restore", "inspect", "doctor", "configure", "build", "test", "run", "benchmark", "pack" })
        {
            services.AddRoute(command, (args, ct) => DeveloperCommand.ExecuteAsync(command, args, ct));
        }

        foreach (string command in new[] { "format", "lint", "analyze" })
        {
            services.AddRoute(command, (args, ct) => ClangCommand.ExecuteAsync(command, args, ct));
        }

        services.AddRoute("project", (scope, args, ct) => ProjectSdkCommand.ExecuteAsync(args, scope.GetRequiredService<VerifiedCMakeInstaller>, ct));
        services.AddRoute("target", TargetCommand.ExecuteAsync);
        _ = services.AddScoped<IApplicationCommand<ContextInspectArguments, ObservedBuildContext>>(_ =>
            new ContextInspectionCommand());
        services.AddTypedRoute<ContextInspectArguments, ObservedBuildContext>("context inspect", TypedCliCommands.InspectAsync);
    }
}

internal sealed class WorkflowCliModule() : CliModule("cmwf.cli.workflow", "cmwf.cli.cmake", "cmwf.cli.profile", "cmwf.application.deployment-storage")
{
    protected override void Register(IServiceCollection services)
    {
        _ = services.AddScoped(scope => new WorkflowCliCommand(scope.GetRequiredService<IWorkflowOperationExecutor>(),
            scope.GetRequiredService<IWorkflowToolchainProvider>(), scope.GetRequiredService<IDeploymentStorageAdministration>()));
        services.AddRoute("workflow", (scope, args, ct) => scope.GetRequiredService<WorkflowCliCommand>().ExecuteAsync(args, ct));
    }
}

internal sealed class NodeCliModule() : CliModule("cmwf.cli.node", "cmwf.cli.tooling", "cmwf.cli.workflow")
{
    protected override void Register(IServiceCollection services)
    {
        _ = services.AddSingleton<NodeEcosystemProvider>();
        _ = services.AddSingleton<IEcosystemProvider>(scope => scope.GetRequiredService<NodeEcosystemProvider>());
        _ = services.AddScoped(scope => new NodeWorkspaceCommand(scope.GetRequiredService<NodeEcosystemProvider>(), scope.GetRequiredService<Func<string?, NodeToolchainService>>()));
        services.AddRoute("tooling node", (scope, args, ct) => scope.GetRequiredService<NodeWorkspaceCommand>().ToolingAsync(args, ct));
        services.AddRoute("tooling vscode", NodeWorkflowCommand.VsCodeAsync);
        services.AddRoute("workflow node", NodeWorkflowCommand.ExecuteAsync);
    }
}

internal sealed class DotNetCliModule() : CliModule("cmwf.cli.dotnet", "cmwf.cli.tooling", "cmwf.cli.workflow")
{
    protected override void Register(IServiceCollection services)
    {
        _ = services.AddSingleton<DotNetEcosystemProvider>();
        _ = services.AddSingleton<IEcosystemProvider>(scope => scope.GetRequiredService<DotNetEcosystemProvider>());
        _ = services.AddScoped(scope => new DotNetWorkspaceCommand(scope.GetRequiredService<DotNetEcosystemProvider>(), scope.GetRequiredService<Func<string?, DotNetToolchainService>>()));
        services.AddRoute("tooling dotnet", (scope, args, ct) => scope.GetRequiredService<DotNetWorkspaceCommand>().ToolingAsync(args, ct));
        services.AddRoute("workflow dotnet", (scope, args, ct) => DotNetWorkflowCommand.ExecuteAsync(args,
            scope.GetRequiredService<Func<string?, DotNetToolchainService>>(), ct));
    }
}

internal sealed class DockerCliModule() : CliModule("cmwf.cli.docker", "cmwf.cli.workflow")
{
    protected override void Register(IServiceCollection services) =>
        services.AddRoute("workflow docker", ProcessWorkflowCommand.DockerAsync);
}

internal sealed class WorkspaceCliModule() : CliModule("cmwf.cli.workspace", "cmwf.cli.cmake", "cmwf.cli.node", "cmwf.cli.dotnet", "cmwf.application.workspace")
{
    protected override void Register(IServiceCollection services)
    {
        _ = services.AddSingleton(scope => new EcosystemProviders([.. scope.GetServices<IEcosystemProvider>()]));
        _ = services.AddScoped(scope => new WorkspaceCommand(scope.GetRequiredService<NodeWorkspaceCommand>(),
            scope.GetRequiredService<DotNetWorkspaceCommand>(), scope.GetRequiredService<EcosystemProviders>(),
            scope.GetRequiredService<Func<string?, WorkspaceCatalog>>()));
        services.AddRoute("workspace", (scope, args, ct) => scope.GetRequiredService<WorkspaceCommand>().ExecuteAsync(args, ct));
    }
}

internal sealed class ProfileCliModule() : CliModule("cmwf.cli.profile", "cmwf.cli.cmake")
{
    protected override void Register(IServiceCollection services)
    {
        _ = services.AddSingleton<IProfileProcess, ProfileProcess>();
        _ = services.AddScoped(scope => ProfileBackendCatalog.CreateDefault(scope.GetRequiredService<IProfileProcess>(),
            scope.GetServices<IProfilerBackend>()));
        _ = services.AddScoped<IWorkflowOperationExecutor>(scope =>
            ProfileWorkflowExecutor.Create(scope.GetRequiredService<ProfileBackendCatalog>()));
        services.AddRoute("dagflow profile", (scope, args, ct) => ProfileCliCommand.ExecuteAsync(args,
            scope.GetRequiredService<IWorkflowOperationExecutor>(), scope.GetRequiredService<IWorkflowToolchainProvider>(), ct));
        services.AddRoute("profile", (scope, args, ct) => args is [string subcommand, ..] &&
            !subcommand.StartsWith('-') && subcommand != "help"
            ? ProfileCliCommand.ExecuteAsync(args, scope.GetRequiredService<IWorkflowOperationExecutor>(),
                scope.GetRequiredService<IWorkflowToolchainProvider>(), ct)
            : DeveloperCommand.ExecuteAsync("profile", args, ct));
    }
}

internal sealed class CampaignCliModule() : CliModule("cmwf.cli.campaigns", "cmwf.cli.cmake", "cmwf.cli.profile")
{
    protected override void Register(IServiceCollection services)
    {
        services.AddRoute("experiment", ExperimentCommand.ExecuteAsync);
        services.AddRoute("dagflow", CampaignCommand.ExecuteAsync);
        foreach (string command in new[] { "mutation", "weak-memory", "fuzz" })
        {
            services.AddRoute(command, (args, ct) => CampaignCommand.ExecuteAsync([command, .. args], ct));
        }
    }
}

internal sealed class HistoryCliModule() : CliModule("cmwf.cli.history")
{
    protected override void Register(IServiceCollection services) =>
        services.AddRoute("history", (args, ct) => args is [.. string[] tail, "--html", string output]
            ? HistoryHtmlAsync(tail, output, ct)
            : HistoryCommand.ExecuteAsync(args, ct));

    private static Task<int> HistoryHtmlAsync(string[] args, string output, CancellationToken ct) =>
        string.Equals(Path.GetExtension(output), ".html", StringComparison.OrdinalIgnoreCase)
        && !output.StartsWith("--", StringComparison.Ordinal)
            ? HistoryCommand.ExecuteAsync(args, data => WorkflowHtmlReport.WriteAsync(output, data, ct), ct)
            : throw new ArgumentException("history --html requires an output path ending in .html.");
}

internal sealed class PipelineCliModule() : CliModule("cmwf.cli.pipeline", "cmwf.application.pipeline-storage")
{
    protected override void Register(IServiceCollection services) =>
        services.AddRoute("pipeline", (scope, args, ct) => PipelineStorageCommand.ExecuteAsync(scope.GetRequiredService<IPipelineStorageAdministration>(), args, ct));
}

internal sealed class RemoteCliModule() : CliModule("cmwf.cli.remote", "cmwf.application.artifacts")
{
    protected override void Register(IServiceCollection services)
    {
        services.AddRoute("remote", (scope, args, ct) => RemoteCommand.ExecuteAsync(scope.GetRequiredService<Func<string, ArtifactCas>>(), args, ct));
        services.AddRoute("cas", (scope, args, ct) => ArtifactCasCommand.ExecuteAsync(scope.GetRequiredService<Func<string, ArtifactCas>>(), args, ct));
    }
}

internal sealed class ScriptingCliModule() : CliModule("cmwf.cli.scripting", "cmwf.cli.workflow", "cmwf.application.plugins", "cmwf.application.scripting")
{
    protected override void Register(IServiceCollection services)
    {
        services.AddRoute("script", (scope, args, ct) => new ScriptCommand(scope.GetRequiredService<IWorkflowScriptService>()).ExecuteAsync(args, ct));
        _ = services.AddScoped<IApplicationCommand<PluginAuthorArguments, PluginAuthorResult>>(scope => new PluginCommand(scope.GetRequiredService<ITrustedPluginService>()));
        services.AddTypedRoute<PluginAuthorArguments, PluginAuthorResult>("plugin author", TypedCliCommands.AuthorAsync);
        _ = services.AddScoped<IApplicationCommand<PluginDiscoveryArguments, IReadOnlyList<ModuleDescriptor>>>(scope => new PluginDiscoveryOperation(scope.GetRequiredService<ITrustedPluginService>()));
        _ = services.AddScoped<IApplicationCommand<PluginInvokeArguments, TextCommandResult>>(scope => new PluginInvokeOperation(scope.GetRequiredService<ITrustedPluginService>()));
        _ = services.AddScoped<IApplicationCommand<PluginComposeArguments, string>>(scope => new PluginComposeOperation(scope.GetRequiredService<ITrustedPluginService>()));
        services.AddTypedRoute<PluginDiscoveryArguments, IReadOnlyList<ModuleDescriptor>>("plugin discover", PluginExtensionCommand.DiscoverAsync);
        services.AddTypedRoute<PluginInvokeArguments, TextCommandResult>("plugin invoke", PluginExtensionCommand.InvokeAsync);
        services.AddTypedRoute<PluginComposeArguments, string>("plugin compose-binary", PluginExtensionCommand.ComposeBinaryAsync);
    }
}

internal sealed class HostCliModule() : CliModule("cmwf.cli.host")
{
    // A serving process owns the Host application lifetime, not a short-lived
    // CLI command lifetime. Select that transport at the process boundary.
    internal static bool IsServingInvocation(string[] args) => args is ["host", "serve", ..];

    internal static Task<int> ExecuteAsync(string[] args, CancellationToken ct) => HostCommand.ExecuteAsync(args,
        args is ["serve", ..] ? WorkspaceAdminRpc.FromEnvironment() : null, ct);

    protected override void Register(IServiceCollection services) => services.AddRoute("host", ExecuteAsync);
}
