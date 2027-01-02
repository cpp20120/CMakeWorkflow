using System.Composition;
using ApplicationFramework.TestContracts;
using CMakeWorkflow.Framework.Mef;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.Composition;

namespace ApplicationFramework.MefPlugin;

public sealed class Component : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("mef", new Version(1, 0), new Version(1, 0), []);

    public void Configure(IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ProbeEvents.Record("mef:configure");
        _ = builder.Services.AddSingleton<IMefProbe>(_ => new MefProbe());
    }

    private sealed class MefProbe : IMefProbe, IAsyncDisposable
    {
        private ExportProvider? provider;

        public async Task<int> ReadAsync(CancellationToken cancellationToken)
        {
            provider ??= await MefExtensionCatalog.CreateAsync(typeof(Component).Assembly, cancellationToken).ConfigureAwait(false);
            Lazy<IMefValue, IDictionary<string, object>> export = provider.GetExports<IMefValue, IDictionary<string, object>>().Single();
            if ((int)export.Metadata["Version"] != 1 || export.IsValueCreated)
            {
                throw new InvalidOperationException("Incorrect MEF metadata or eager export activation.");
            }
            ProbeEvents.Record("mef:metadata");
            return export.Value.Value;
        }

        public async ValueTask DisposeAsync()
        {
            if (provider is not null)
            {
                await provider.DisposeAsync().ConfigureAwait(false);
                provider = null;
            }
        }
    }
}

[Export(typeof(IMefValue))]
[ExportMetadata("Version", 1)]
[Shared]
public sealed class ValueExport : IMefValue, IDisposable
{
    public ValueExport()
    {
        ProbeEvents.Record("mef:create");
    }

    public int Value => 42;
    public void Dispose() => ProbeEvents.Record("mef:dispose");
}
