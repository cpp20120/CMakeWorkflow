using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Pipelines;
using Microsoft.ServiceHub.Framework;
using Microsoft.ServiceHub.Framework.Services;
using Microsoft.VisualStudio.Shell.ServiceBroker;
using Microsoft.VisualStudio.Utilities.ServiceBroker;
using Nerdbank.Streams;

namespace CMakeWorkflow.Framework.ServiceBroker;

/// <summary>A versioned, binary service offer. External access is opt-in per service and per authenticated connection.</summary>
public sealed record BinaryServiceOffer(ServiceRpcDescriptor Descriptor, BrokeredServiceFactory Factory, bool AllowExternal = false);

/// <summary>Optional ServiceHub composition root. The caller authenticates and authorizes transport peers;
/// this type neither listens on a network nor loads code from remote peers.</summary>
public sealed class BinaryBroker : IDisposable
{
    private readonly ImmutableDictionary<ServiceMoniker, BinaryServiceOffer> _offers;
    private readonly List<IDisposable> _registrations = [];
    private readonly IServiceBroker _broker;
    private readonly OfferView _local;
    private readonly Lock _lifetime = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;
    private const string ControlChannel = "cmwf-broker/v1";

    public BinaryBroker(IEnumerable<BinaryServiceOffer> offers, TraceSource traceSource)
    {
        ArgumentNullException.ThrowIfNull(offers);
        ArgumentNullException.ThrowIfNull(traceSource);
        _offers = offers.ToImmutableDictionary(offer => offer.Descriptor.Moniker);
        foreach (BinaryServiceOffer offer in _offers.Values)
        {
            ArgumentNullException.ThrowIfNull(offer.Factory);
            if (!IsBinary(offer.Descriptor) || offer.Descriptor.Moniker.Version is null ||
                offer.Descriptor.Moniker.Name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Only explicit, versioned binary service descriptors are admitted.", nameof(offers));
            }
        }

        ImmutableDictionary<ServiceMoniker, ServiceRegistration> registrations = _offers.Keys.ToImmutableDictionary(
            moniker => moniker, _ => new ServiceRegistration(ServiceAudience.Local, null, allowGuestClients: true));
        // Bootstrap is local-only and denies protected operations. Never expose this intrinsic descriptor on a pipe.
        registrations = registrations.Add(FrameworkServices.Authorization.Moniker,
            new ServiceRegistration(ServiceAudience.Local, null, allowGuestClients: true));
        BrokerContainer container = new(registrations, traceSource);
        _broker = container.GetFullAccessServiceBroker();
        _local = new OfferView(_broker, _offers);
        try
        {
            _registrations.Add(container.Proffer(FrameworkServices.Authorization, (_, _, _, _) => new ValueTask<object?>(new DenyAuthorization())));
            foreach (BinaryServiceOffer offer in _offers.Values)
            {
                _registrations.Add(container.Proffer(offer.Descriptor, offer.Factory));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Creates a restricted local view for standard ServiceBrokerClient rentals.</summary>
    public IServiceBroker Local
    {
        get
        {
            lock (_lifetime)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return ServiceBrokerAggregator.NonDisposable(_local);
            }
        }
    }

    /// <summary>The exact versioned control descriptor. Services must use a supported binary descriptor as well.</summary>
    public static ServiceJsonRpcPolyTypeDescriptor ControlDescriptor { get; } = CreateControl();

    /// <summary>Serves an already authenticated connection until it closes or is canceled.
    /// The caller must supply the service monikers approved for this peer. The stream is owned by this operation.</summary>
    public async Task ServeAsync(Stream authenticatedStream, IEnumerable<ServiceMoniker> approvedServices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authenticatedStream);
        ArgumentNullException.ThrowIfNull(approvedServices);
        using CancellationTokenSource connectionLifetime = LinkLifetime(cancellationToken);
        CancellationToken connectionToken = connectionLifetime.Token;
        ImmutableHashSet<ServiceMoniker> approved = [.. approvedServices];
        ImmutableDictionary<ServiceMoniker, BinaryServiceOffer> permitted = _offers
            .Where(pair => pair.Value.AllowExternal && approved.Contains(pair.Key)).ToImmutableDictionary();
        using OfferView view = new(_broker, permitted);
        await using MultiplexingStream multiplex = await MultiplexingStream.CreateAsync(authenticatedStream, connectionToken).ConfigureAwait(false);
        MultiplexingStream.Channel channel = await multiplex.OfferChannelAsync(ControlChannel, connectionToken).ConfigureAwait(false);
        await using MultiplexingRelayServiceBroker relay = new(view, multiplex);
        ControlDescriptor.ConstructRpc(relay, channel);
        await relay.Completion.WaitAsync(connectionToken).ConfigureAwait(false);
    }

    /// <summary>Connects to an authenticated peer with the same versioned binary control contract.
    /// The returned Microsoft broker owns the connection and should be disposed.</summary>
    public static async Task<RemoteServiceBroker> ConnectAsync(Stream authenticatedStream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authenticatedStream);
        MultiplexingStream multiplex = await MultiplexingStream.CreateAsync(authenticatedStream, cancellationToken).ConfigureAwait(false);
        try
        {
            MultiplexingStream.Channel channel = await multiplex.AcceptChannelAsync(ControlChannel, cancellationToken).ConfigureAwait(false);
            IRemoteServiceBroker proxy = ControlDescriptor.ConstructRpc<IRemoteServiceBroker>(channel);
            return await RemoteServiceBroker.ConnectToMultiplexingServerAsync(proxy, multiplex, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await multiplex.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Revokes new acquisitions and signals connection shutdown. Hosts await their ServeAsync tasks
    /// before releasing services on which the broker factories depend.</summary>
    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try
        {
            _shutdown.Cancel();
        }
        finally
        {
            _shutdown.Dispose();
            _local.Dispose();
            for (int i = _registrations.Count - 1; i >= 0; --i)
            {
                _registrations[i].Dispose();
            }
            _registrations.Clear();
        }
    }

    private CancellationTokenSource LinkLifetime(CancellationToken external)
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, external);
        }
    }

    private static ServiceJsonRpcPolyTypeDescriptor CreateControl()
    {
        // Reuse Microsoft's shape and target metadata, but never its default UTF8 JSON control descriptor.
        ServiceJsonRpcPolyTypeDescriptor framework = (ServiceJsonRpcPolyTypeDescriptor)FrameworkServices.RemoteServiceBroker;
        return new ServiceJsonRpcPolyTypeDescriptor(new ServiceMoniker("CMakeWorkflow.Framework.BinaryBroker", new Version(1, 0)),
            ServiceJsonRpcPolyTypeDescriptor.Formatters.NerdbankMessagePack,
            ServiceJsonRpcPolyTypeDescriptor.MessageDelimiters.BigEndianInt32LengthHeader,
            framework.TypeShapeProvider).WithRpcTargetMetadata(framework.RpcTargetMetadata);
    }

    private static bool IsBinary(ServiceRpcDescriptor descriptor) => descriptor switch
    {
        ServiceJsonRpcDescriptor jsonRpc => jsonRpc.Formatter == ServiceJsonRpcDescriptor.Formatters.MessagePack &&
            jsonRpc.MessageDelimiter == ServiceJsonRpcDescriptor.MessageDelimiters.BigEndianInt32LengthHeader,
        ServiceJsonRpcPolyTypeDescriptor poly => poly.Formatter == ServiceJsonRpcPolyTypeDescriptor.Formatters.NerdbankMessagePack &&
            poly.MessageDelimiter == ServiceJsonRpcPolyTypeDescriptor.MessageDelimiters.BigEndianInt32LengthHeader,
        _ => false,
    };

    private sealed class BrokerContainer(ImmutableDictionary<ServiceMoniker, ServiceRegistration> registrations, TraceSource traceSource)
        : GlobalBrokeredServiceContainer(registrations, false, null, traceSource)
    {
        public override IReadOnlyDictionary<string, string> LocalUserCredentials => ImmutableDictionary<string, string>.Empty;
    }

    private sealed class DenyAuthorization : IAuthorizationService
    {
        public event EventHandler? CredentialsChanged { add { } remove { } }
        public event EventHandler? AuthorizationChanged { add { } remove { } }
        public ValueTask<bool> CheckAuthorizationAsync(ProtectedOperation operation, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
        public ValueTask<IReadOnlyDictionary<string, string>> GetCredentialsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, string>>(ImmutableDictionary<string, string>.Empty);
    }

    // Only admission policy: discovery, factories, connections and rentals are ServiceHub's.
    private sealed class OfferView(IServiceBroker broker, ImmutableDictionary<ServiceMoniker, BinaryServiceOffer> offers) : IServiceBroker, IDisposable
    {
        private EventHandler<BrokeredServicesChangedEventArgs>? _availabilityChanged;
        private bool _disposed;
        public event EventHandler<BrokeredServicesChangedEventArgs>? AvailabilityChanged
        {
            add
            {
                if (_availabilityChanged is null)
                {
                    broker.AvailabilityChanged += OnAvailabilityChanged;
                }
                _availabilityChanged += value;
            }
            remove
            {
                _availabilityChanged -= value;
                if (_availabilityChanged is null)
                {
                    broker.AvailabilityChanged -= OnAvailabilityChanged;
                }
            }
        }

        public async ValueTask<T?> GetProxyAsync<T>(ServiceRpcDescriptor descriptor, ServiceActivationOptions options = default, CancellationToken cancellationToken = default) where T : class
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!offers.TryGetValue(descriptor.Moniker, out BinaryServiceOffer? offer) || !offer.Descriptor.Equals(descriptor))
            {
                return null;
            }

            options.ClientCredentials = null;
            IDuplexPipe? pipe = await broker.GetPipeAsync(offer.Descriptor.Moniker, options, cancellationToken).ConfigureAwait(false);
            return pipe is null ? null : offer.Descriptor.ConstructRpc<T>(options.ClientRpcTarget, pipe);
        }

        public ValueTask<IDuplexPipe?> GetPipeAsync(ServiceMoniker serviceMoniker, ServiceActivationOptions options = default, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            // The authenticated transport/approved list is the identity boundary, not a peer-supplied credentials map.
            options.ClientCredentials = null;
            return offers.ContainsKey(serviceMoniker)
                ? broker.GetPipeAsync(serviceMoniker, options, cancellationToken)
                : ValueTask.FromResult<IDuplexPipe?>(null);
        }

        public void Dispose()
        {
            _disposed = true;
            broker.AvailabilityChanged -= OnAvailabilityChanged;
            _availabilityChanged = null;
        }

        private void OnAvailabilityChanged(object? sender, BrokeredServicesChangedEventArgs args)
        {
            ImmutableHashSet<ServiceMoniker> impacted = [.. args.ImpactedServices.Where(offers.ContainsKey)];
            if (impacted.Count > 0)
            {
                _availabilityChanged?.Invoke(this, new BrokeredServicesChangedEventArgs(impacted));
            }
        }
    }
}
