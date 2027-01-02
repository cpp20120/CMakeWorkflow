using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Commands;

// Compatibility binding for historical raw CLI argument tails. The registry
// describes routes only; it does not parse options, rewrite arguments, or
// alter public help, exception, stdout/stderr and exit-code semantics.
internal sealed class CliRoute(string name, Func<IServiceProvider, string[], CancellationToken, Task<int>> execute)
{
    private readonly string[] prefix = name.Split(' ');
    internal string Name { get; } = name;
    internal int Length => prefix.Length;

    internal bool Matches(ReadOnlySpan<string> args) =>
        args.Length >= prefix.Length && args[..prefix.Length].SequenceEqual(prefix.AsSpan());

    internal Task<int> InvokeAsync(IServiceProvider scope, string[] args, CancellationToken ct) =>
        execute(scope, args[prefix.Length..], ct);
}

internal sealed class CliCommandCatalog
{
    private readonly CliRoute[] routes;

    public CliCommandCatalog(IEnumerable<CliRoute> routes)
    {
        this.routes = [.. routes.OrderByDescending(route => route.Length).ThenBy(route => route.Name, StringComparer.Ordinal)];
        if (this.routes.Any(route => string.IsNullOrWhiteSpace(route.Name)) ||
            this.routes.Select(route => route.Name).Distinct(StringComparer.Ordinal).Count() != this.routes.Length)
        {
            throw new InvalidOperationException("CLI routes must have unique nonempty names.");
        }
    }

    internal CliRoute? Find(string[] args) => routes.FirstOrDefault(route => route.Matches(args));
}

internal sealed class CliCommandModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.cli.commands", new Version(1, 0), new Version(1, 0), []);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder) =>
        _ = builder.Services.AddSingleton(services => new CliCommandCatalog(services.GetServices<CliRoute>()));
}

internal static class CliRouteRegistration
{
    internal static void AddRoute(this IServiceCollection services, string name,
        Func<string[], CancellationToken, Task<int>> execute) =>
        _ = services.AddSingleton(new CliRoute(name, (_, args, ct) => execute(args, ct)));

    internal static void AddRoute(this IServiceCollection services, string name,
        Func<IServiceProvider, string[], CancellationToken, Task<int>> execute) =>
        _ = services.AddSingleton(new CliRoute(name, execute));

    internal static void AddTypedRoute<TRequest, TResult>(this IServiceCollection services, string name,
        Func<IApplicationCommand<TRequest, TResult>, string[], CancellationToken, Task<int>> bindAndInvoke) =>
        services.AddRoute(name, (scope, args, ct) => bindAndInvoke(
            scope.GetRequiredService<IApplicationCommand<TRequest, TResult>>(), args, ct));
}
