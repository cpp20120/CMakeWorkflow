namespace ApplicationFramework.BrokerContracts;

public interface IEcho
{
    Task<int> EchoAsync(int n, CancellationToken cancellationToken);
}
