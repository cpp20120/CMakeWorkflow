using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CMakeWorkflow.Framework.ServiceBroker;

/// <summary>Explicit mutual TLS with out-of-band exact certificate pins.
/// Caller owns endpoint selection and the approved service set; a pin is not a CA trust store.
/// Rotating or revoking a peer requires replacing its configured pin and closing its active connection.</summary>
public static class PinnedBrokerTransport
{
    public static async Task<SslStream> ConnectAsync(Stream transport, string targetHost, X509Certificate2 certificate,
        string expectedServerSha256, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        byte[] pin = ParsePin(expectedServerSha256);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(certificate);
        SslStream tls = new(transport, leaveInnerStreamOpen: false, (_, peer, _, _) => IsPinned(peer, pin));
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                ClientCertificates = [certificate],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken).ConfigureAwait(false);
            RequireMutual(tls, pin);
            return tls;
        }
        catch
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<SslStream> AcceptAsync(Stream transport, X509Certificate2 certificate,
        string expectedClientSha256, CancellationToken cancellationToken)
    {
        byte[] pin = ParsePin(expectedClientSha256);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(certificate);
        SslStream tls = new(transport, leaveInnerStreamOpen: false, (_, peer, _, _) => IsPinned(peer, pin));
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = true,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken).ConfigureAwait(false);
            RequireMutual(tls, pin);
            return tls;
        }
        catch
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static byte[] ParsePin(string sha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        byte[] pin = Convert.FromHexString(sha256);
        return pin.Length == 32 ? pin : throw new ArgumentException("Expected exactly 32-byte SHA256 certificate pin.", nameof(sha256));
    }

    private static bool IsPinned(X509Certificate? certificate, byte[] expected) => certificate is X509Certificate2 peer &&
        peer.NotBefore.ToUniversalTime() <= DateTime.UtcNow && peer.NotAfter.ToUniversalTime() >= DateTime.UtcNow &&
        CryptographicOperations.FixedTimeEquals(peer.GetCertHash(HashAlgorithmName.SHA256), expected);

    private static void RequireMutual(SslStream tls, byte[] expected)
    {
        if (!tls.IsMutuallyAuthenticated || !tls.IsEncrypted || !IsPinned(tls.RemoteCertificate, expected))
        {
            throw new AuthenticationException("Mutual TLS peer pin verification failed.");
        }
    }
}
