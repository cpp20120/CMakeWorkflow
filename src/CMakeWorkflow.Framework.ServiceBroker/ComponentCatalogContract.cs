using MessagePack;
using System.Collections.Immutable;
using Microsoft.ServiceHub.Framework;

namespace CMakeWorkflow.Framework.ServiceBroker;

/// <summary>Provisional versioned read-only application component inventory.</summary>
[MessagePackObject]
public sealed record ComponentCatalogEntry([property: Key(0)] string Id, [property: Key(1)] string Version,
    [property: Key(2)] string RequiredContractVersion, [property: Key(3)] ImmutableArray<string> Dependencies);

public interface IComponentCatalogService
{
    Task<ComponentCatalogEntry[]> ReadAsync(CancellationToken cancellationToken);
}

public static class ComponentCatalogServiceContract
{
    public static ServiceJsonRpcDescriptor Descriptor { get; } = new(
        new ServiceMoniker("CMakeWorkflow.Framework.ComponentCatalog", new Version(1, 0)),
        ServiceJsonRpcDescriptor.Formatters.MessagePack, ServiceJsonRpcDescriptor.MessageDelimiters.BigEndianInt32LengthHeader);
}
