using ApplicationFramework.BrokerContracts;

namespace CMakeWorkflow.Framework.ServiceBroker.Tests;

internal sealed class Echo : IEcho
{
    public Task<int> EchoAsync(int n, CancellationToken cancellationToken) => Task.FromResult(n);
}
