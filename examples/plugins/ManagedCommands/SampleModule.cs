using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Sample.ManagedCommands;

public sealed class SampleModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("sample.commands", new Version(1, 0), new Version(1, 0), []);

    public void Configure(IHostApplicationBuilder builder)
    {
        builder.Services.AddKeyedScoped<IApplicationCommand<TextCommandRequest, TextCommandResult>>("sample.join", (_, _) => new JoinCommand());
        builder.Services.AddKeyedScoped<IApplicationCommand<TextCommandRequest, TextCommandResult>>("sample.count", (_, _) => new CountCommand());
    }

    private sealed class JoinCommand : IApplicationCommand<TextCommandRequest, TextCommandResult>
    {
        public ApplicationCommandDescriptor Descriptor { get; } = new("sample.join", new Version(1, 1), "Join argument tokens");

        public Task<TextCommandResult> ExecuteAsync(TextCommandRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new TextCommandResult(0, string.Join("|", request.Arguments) + Environment.NewLine));
        }
    }

    private sealed class CountCommand : IApplicationCommand<TextCommandRequest, TextCommandResult>
    {
        public ApplicationCommandDescriptor Descriptor { get; } = new("sample.count", new Version(1, 0), "Count argument tokens");

        public Task<TextCommandResult> ExecuteAsync(TextCommandRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new TextCommandResult(0, request.Arguments.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + Environment.NewLine));
        }
    }
}
