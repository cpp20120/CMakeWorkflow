using CMakeWorkflow.Framework;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Host.Sessions;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Node.Tooling;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Profiling.Capture;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Tooling.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static class HostApplicationCompositionTests
{
    internal static async Task RunAsync()
    {
        using ILoggerFactory borrowed = LoggerFactory.Create(_ => { });
        HttpClient downloads;
        using (IHost host = HostApplicationComposition.CreateBuilder(borrowedLogger: borrowed).Build())
        {
            IServiceProvider services = host.Services;
            Check(ReferenceEquals(services.GetRequiredService<ILoggerFactory>(), borrowed), "borrowed logger identity");
            ModuleCatalog catalog = services.GetRequiredService<ModuleCatalog>();
            Check(catalog.Ordered.Select(module => module.Id).SequenceEqual(
                ["cmwf.host.policy", "cmwf.tooling.platform", "cmwf.host.ecosystem", "cmwf.host.tooling", "cmwf.host.workflow-services", "cmwf.host.operations"]), "private static composition");
            HostOperationComposition operations = services.GetRequiredService<HostOperationComposition>();
            Check(operations.ResolveRecovery("workflow") is CMakeOperationDomain { ResumeExclusive: false } &&
                  operations.ResolveRecovery("process") is ProcessOperationDomain { ResumeExclusive: true },
                "registered durable domains and recovery reservation policy");
            await VerifyOperationAdmissionAsync(operations);
            await VerifyLaunchCatalogAsync(services, operations);
            Check(!services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested,
                "private composition does not start Generic Host signal/SCM lifetime");
            Check(services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout == Timeout.InfiniteTimeSpan,
                "infinite drain contract");
            downloads = services.GetRequiredService<HttpClient>();
            Check(downloads.Timeout == TimeSpan.FromMinutes(10) &&
                  downloads.DefaultRequestHeaders.UserAgent.ToString() == "CMakeWorkflow-Tooling/1.0", "download policy");
            Check(ReferenceEquals(services.GetRequiredService<ICMakeInstaller>(), services.GetRequiredService<VerifiedCMakeInstaller>()),
                "one verified installer owned by the shared platform composition");
            HostEcosystemServices ecosystems = services.GetRequiredService<HostEcosystemServices>();
            Check(ReferenceEquals(ecosystems.Node, services.GetRequiredService<NodeEcosystemProvider>()) &&
                  ReferenceEquals(ecosystems.DotNet, services.GetRequiredService<DotNetEcosystemProvider>()) &&
                  ReferenceEquals(ecosystems.NodeToolchains, services.GetRequiredService<Func<string?, NodeToolchainService>>()) &&
                  ReferenceEquals(ecosystems.DotNetToolchains, services.GetRequiredService<Func<string?, DotNetToolchainService>>()),
                "Host inspection uses the actual registered ecosystem and toolchain services");
            Func<string, ToolingService> factory = services.GetRequiredService<Func<string, ToolingService>>();
            Check(ReferenceEquals(factory, services.GetRequiredService<Func<string, ToolingService>>()), "one shared factory");
            Check(!ReferenceEquals(factory(Path.GetTempPath()), factory(Path.GetTempPath())), "per-workspace runtime instances");
        }

        // Standard DI must dispose its owned downloader and must not dispose
        // the logger supplied by the embedding caller.
        _ = borrowed.CreateLogger("after-private-host");
        try
        {
            downloads.CancelPendingRequests();
            throw new InvalidOperationException("DI-owned download client was not disposed.");
        }
        catch (ObjectDisposedException)
        {
        }

        using IHost persistent = HostApplicationComposition.CreateBuilder(
            new PersistentHostTransportModule("unused", null, new(1, 1, 0)), borrowed).Build();
        Check(persistent.Services.GetRequiredService<ModuleCatalog>().Ordered.Select(module => module.Id)
            .SequenceEqual(["cmwf.host.policy", "cmwf.tooling.platform", "cmwf.host.ecosystem", "cmwf.host.tooling", "cmwf.host.workflow-services", "cmwf.host.operations", "cmwf.host.transport"]),
            "persistent composition has same modules plus transport");
        Check(persistent.Services.GetServices<IHostedService>().OfType<PersistentHostService>().Count() == 1,
            "exactly one persistent transport");
        VerifyConfigurationBoundaries(borrowed);
        await VerifyProfileScopeAsync(borrowed);
        await Console.Out.WriteLineAsync("Shared Host policy/tooling/operation composition and DI ownership passed.");
    }

    private static async Task VerifyLaunchCatalogAsync(IServiceProvider services, HostOperationComposition operations)
    {
        ProcessLaunchCatalog catalog = services.GetRequiredService<ProcessLaunchCatalog>();
        Check(ReferenceEquals(catalog, operations.ProcessLaunches), "durable execution uses the registered launch catalog");
        string hash = new('a', 64);
        ProcessWorkflowManifest mixed = new(1, "process",
        [
            new("literal", "dotnet"),
            new("cmake", null, CMakeBuildDirectory: "build"),
            new("node", null, Node: new(".", hash, NodeOperationKind.Build)),
            new("dotnet", null, DotNet: new("App.csproj", hash, DotNetOperationKind.Build)),
            new("docker", null, Docker: new(DockerOperationKind.Version)),
            new("http", null, Docker: new(DockerOperationKind.Version) { Backend = DockerBackend.EngineHttp })
        ]);
        IReadOnlyDictionary<string, ProcessLaunchProvider> launches = catalog.Bind(mixed);
        Check(mixed.Nodes.Select(node => launches[node.Id].Id).SequenceEqual(["literal", "cmake", "node", "dotnet", "docker-child", "docker-http"]),
            "all typed node shapes bind to their providers, with Docker HTTP retaining its transport boundary");
        try
        {
            _ = new ProcessLaunchCatalog([ProcessLaunchProvider.Literal, ProcessLaunchProvider.Literal]);
            throw new InvalidOperationException("Duplicate launch registration admitted.");
        }
        catch (ArgumentException)
        {
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory("p17-launch-catalog-");
        try
        {
            WorkspaceReadPaths paths = new(temp.FullName);
            ProcessWorkflowManifest literal = new(1, "process",
                [new("first", Environment.ProcessPath, ["--version"]), new("second", Environment.ProcessPath, ["--version"], ["first"])]);
            int code = await ProcessWorkflowRunner.RunAsync(literal, hash, paths, Path.Combine(temp.FullName, "run"), 2,
                () => Task.CompletedTask, launchPlan: catalog.Bind(literal));
            Check(code == 0 && Directory.GetFiles(Path.Combine(temp.FullName, "run"), "*.stdout.log").Length == 2,
                "registered adapters executed a dependency graph through the existing runner and supervisor");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyProfileScopeAsync(ILoggerFactory borrowed)
    {
        ScopeProbeModule extension = new();
        using IHost host = HostApplicationComposition.CreateBuilder(borrowedLogger: borrowed,
            additionalModules: [extension]).Build();
        HostWorkflowServices services = host.Services.GetRequiredService<HostWorkflowServices>();
        Check(extension.Created == 0, "profile provider not activated when composing or resolving Host runtime services");
        WorkflowToolchainBinding binding = new(EnvironmentProfileId: "extension.scope-probe");
        WorkflowToolchainRuntime inspection = await services.InspectionToolchains.ResolveAsync(binding, CancellationToken.None);
        WorkflowToolchainRuntime sourceBound = await services.ToolchainFor("source", Path.GetTempPath())
            .ResolveAsync(binding, CancellationToken.None);
        Check(extension.ToolchainResolutions == 2 && inspection.EnvironmentProfileId == binding.EnvironmentProfileId &&
              sourceBound.EnvironmentProfileId == binding.EnvironmentProfileId,
            "same registered external resolver used in inspection and source-bound workflow factory");
        await using HostProfileLease lease = await services.ProfileForAsync(nativeEvidence: true, nativeAnalysis: false,
            CancellationToken.None);
        Check(extension.Created == 1 && extension.Disposed == 0 && lease.Executor.Supports("profile"),
            "registered scoped backend activated in owned operation scope");
        await lease.DisposeAsync();
        Check(extension.Disposed == 1, "profile operation scope disposed exactly once");

        using DurableExecutionCoordinator coordinator = new(null, CancellationToken.None,
            operations: host.Services.GetRequiredService<HostOperationComposition>());
        await using (HostProfileLease connection = await coordinator.BeginConnectionProfileAsync(CancellationToken.None))
        {
            Check(extension.Created == 2 && extension.Disposed == 1 && connection.Executor.Supports("profile"),
                "connection replay borrows the same registered scoped backend");
        }

        Check(extension.Disposed == 2, "connection replay scope disposed exactly once");
    }

    private sealed class ScopeProbeModule : IApplicationModule
    {
        public ModuleDescriptor Descriptor { get; } = new("probe.profile", new Version(1, 0), new Version(1, 0),
            [new(HostWorkflowServiceModule.Metadata.Id, HostWorkflowServiceModule.Metadata.Version)]);
        internal int Created { get; private set; }
        internal int Disposed { get; private set; }
        internal int ToolchainResolutions { get; private set; }

        public void Configure(IHostApplicationBuilder builder)
        {
            _ = builder.Services.AddScoped<IProfilerBackend>(_ =>
            {
                Created++;
                return new ProbeBackend(this);
            });
            _ = builder.Services.AddSingleton<IWorkflowToolchainProfileProvider>(_ => new ProbeToolchain(this));
        }

        private sealed class ProbeToolchain(ScopeProbeModule owner) : IWorkflowToolchainProfileProvider
        {
            public string ProfileId => "extension.scope-probe";

            public Task<WorkflowToolchainRuntime> ResolveAsync(WorkflowToolchainBinding binding, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                owner.ToolchainResolutions++;
                return Task.FromResult(new WorkflowToolchainRuntime(Path.Combine(Path.GetTempPath(), "probe-cmake"), null,
                    Path.Combine(Path.GetTempPath(), "probe-cxx"), null, binding.EnvironmentProfileId, binding.Generator,
                    "test-fingerprint", new Dictionary<string, string>()));
            }
        }

        private sealed class ProbeBackend(ScopeProbeModule owner) : IProfilerBackend, IAsyncDisposable
        {
            public ProfileCapabilities Capabilities { get; } = new("scope-probe", ["cpu"], "test-event",
                "test-launch", "test-start", "test-attribution", ["probe"]);

            public Task<ProfileResult> CaptureAsync(ProfileRequest request, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("Scope ownership fixture must not start a capture.");

            public ValueTask DisposeAsync()
            {
                owner.Disposed++;
                return ValueTask.CompletedTask;
            }
        }
    }

    private static async Task VerifyOperationAdmissionAsync(HostOperationComposition operations)
    {
        try
        {
            _ = new HostOperationComposition([new ProcessOperationDomain(), new ProcessOperationDomain()]);
            throw new InvalidOperationException("Duplicate durable domain accepted.");
        }
        catch (ArgumentException)
        {
        }

        using DurableExecutionCoordinator coordinator = new(CancellationToken.None);
        ExecutionStartRequest request = new("unknown", "id", "unused", "unused", 1, "unused");
        await RejectAsync(() => operations.StartAsync(coordinator, "unused", request, CancellationToken.None),
            "unknown_execution_domain");
        await RejectAsync(() => operations.StartAsync(coordinator, "unused",
            request with { Domain = "process", SourceSnapshotId = "snapshot", Only = ["node"] }, CancellationToken.None),
            "source_snapshot_unsupported_for_process");
        await RejectAsync(() => operations.StartAsync(coordinator, "unused",
            request with { Domain = "process", Only = ["node"] }, CancellationToken.None),
            "workflow_options_unsupported_for_process");
        try
        {
            _ = operations.ResolveRecovery("unknown");
            throw new InvalidOperationException("Unknown recovery domain accepted.");
        }
        catch (InvalidOperationException error) when (error.Message == "resume_unsupported_for_execution_domain")
        {
        }
    }

    private static async Task RejectAsync(Func<Task> admission, string message)
    {
        try
        {
            await admission();
            throw new InvalidOperationException("Invalid admission was accepted: " + message);
        }
        catch (InvalidOperationException error) when (error.Message == message)
        {
        }
    }

    private static void VerifyConfigurationBoundaries(ILoggerFactory borrowed)
    {
        const string level = "CMAKEWORKFLOW_HOST_LOG_LEVEL";
        const string budget = "CMAKEWORKFLOW_HOST_CPU_BUDGET";
        string? previousLevel = Environment.GetEnvironmentVariable(level);
        string? previousBudget = Environment.GetEnvironmentVariable(budget);
        try
        {
            Environment.SetEnvironmentVariable(level, "invalid-level");
            Environment.SetEnvironmentVariable(budget, "invalid-budget");
            using IHost privateHost = HostApplicationComposition.CreateBuilder(borrowedLogger: borrowed).Build();
            Check(ReferenceEquals(privateHost.Services.GetRequiredService<ILoggerFactory>(), borrowed),
                "embedded caller owns logging policy; private Host ignores persistent resource inputs");
            try
            {
                _ = HostApplicationComposition.CreateBuilder();
                throw new InvalidOperationException("Invalid configured logging level was accepted.");
            }
            catch (ArgumentException error) when (error.Message.Contains(level, StringComparison.Ordinal))
            {
            }

            Environment.SetEnvironmentVariable(level, "Warning");
            using IHost owned = HostApplicationComposition.CreateBuilder().Build();
            Check(!ReferenceEquals(owned.Services.GetRequiredService<ILoggerFactory>(), borrowed),
                "unborrowed private Host owns standard logging");
            try
            {
                _ = HostApplicationComposition.CreateBuilder(new PersistentHostTransportModule("unused", null, null));
                throw new InvalidOperationException("Invalid persistent resource budget was accepted.");
            }
            catch (ArgumentException error) when (error.Message.Contains(budget, StringComparison.Ordinal))
            {
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(level, previousLevel);
            Environment.SetEnvironmentVariable(budget, previousBudget);
        }
    }

    private static void Check(bool success, string description)
    {
        if (!success)
        {
            throw new InvalidOperationException(description);
        }
    }
}
