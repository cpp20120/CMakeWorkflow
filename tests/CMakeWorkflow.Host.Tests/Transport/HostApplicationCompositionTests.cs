using CMakeWorkflow.Framework;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Tooling.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static class HostApplicationCompositionTests
{
    internal static void Run()
    {
        using ILoggerFactory borrowed = LoggerFactory.Create(_ => { });
        HttpClient downloads;
        using (IHost host = HostApplicationComposition.CreateBuilder(borrowedLogger: borrowed).Build())
        {
            IServiceProvider services = host.Services;
            Check(ReferenceEquals(services.GetRequiredService<ILoggerFactory>(), borrowed), "borrowed logger identity");
            ModuleCatalog catalog = services.GetRequiredService<ModuleCatalog>();
            Check(catalog.Ordered.Select(module => module.Id).SequenceEqual(
                ["cmwf.host.policy", "cmwf.host.tooling"]), "private static composition");
            Check(!services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested,
                "private composition does not start Generic Host signal/SCM lifetime");
            Check(services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout == Timeout.InfiniteTimeSpan,
                "infinite drain contract");
            downloads = services.GetRequiredService<HttpClient>();
            Check(downloads.Timeout == TimeSpan.FromMinutes(10) &&
                  downloads.DefaultRequestHeaders.UserAgent.ToString() == "CMakeWorkflow-Tooling/1.0", "download policy");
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
            .SequenceEqual(["cmwf.host.policy", "cmwf.host.tooling", "cmwf.host.transport"]),
            "persistent composition has same modules plus transport");
        Check(persistent.Services.GetServices<IHostedService>().OfType<PersistentHostService>().Count() == 1,
            "exactly one persistent transport");
        VerifyConfigurationBoundaries(borrowed);
        Console.WriteLine("Shared Host policy/tooling composition and DI ownership passed.");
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
