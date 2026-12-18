using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace RemoteDesk.Network.Security;

public sealed record TlsClientUpgradeResult(
    SslStream Stream,
    SslProtocols NegotiatedProtocol,
    string RemoteCertificateFingerprint);

public sealed record TlsServerUpgradeResult(
    SslStream Stream,
    SslProtocols NegotiatedProtocol);

public sealed class TlsCertificateMismatchException : AuthenticationException
{
    public TlsCertificateMismatchException(string targetHost, string expectedFingerprint, string observedFingerprint, string message)
        : base(message)
    {
        TargetHost = targetHost;
        ExpectedFingerprint = expectedFingerprint;
        ObservedFingerprint = observedFingerprint;
    }

    public string TargetHost { get; }
    public string ExpectedFingerprint { get; }
    public string ObservedFingerprint { get; }
}

/// <summary>
/// Upgrades raw LAN TCP streams to encrypted TLS 1.3 (with TLS 1.2 fallback on older Windows builds)
/// and verifies peer certificate fingerprints (TOFU pinning) without requiring Internet CA chains.
/// </summary>
public static class TlsTransportHelper
{
    public const SslProtocols AllowedProtocols = SslProtocols.Tls13 | SslProtocols.Tls12;

    public static async Task<TlsServerUpgradeResult> UpgradeServerAsync(
        Stream innerStream,
        X509Certificate2 serverCertificate,
        CancellationToken cancellationToken)
    {
        var sslStream = new SslStream(innerStream, leaveInnerStreamOpen: false);
        try
        {
            var serverOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = serverCertificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = AllowedProtocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };

            await sslStream.AuthenticateAsServerAsync(serverOptions, cancellationToken).ConfigureAwait(false);
            return new TlsServerUpgradeResult(sslStream, sslStream.SslProtocol);
        }
        catch
        {
            await sslStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<TlsClientUpgradeResult> UpgradeClientAsync(
        Stream innerStream,
        string targetHost,
        string? pinnedFingerprint,
        CancellationToken cancellationToken)
    {
        string? observedFingerprint = null;
        bool fingerprintMismatch = false;

        var sslStream = new SslStream(
            innerStream,
            leaveInnerStreamOpen: false,
            userCertificateValidationCallback: (_, certificate, _, _) =>
            {
                if (certificate is null)
                {
                    return false;
                }

                using var cert2 = new X509Certificate2(certificate);
                observedFingerprint = NodeCertificateProvider.FormatFingerprint(cert2);

                if (!string.IsNullOrWhiteSpace(pinnedFingerprint)
                    && !string.Equals(pinnedFingerprint, observedFingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    fingerprintMismatch = true;
                    return false;
                }

                return true;
            });

        try
        {
            var clientOptions = new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = AllowedProtocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };

            await sslStream.AuthenticateAsClientAsync(clientOptions, cancellationToken).ConfigureAwait(false);
            return new TlsClientUpgradeResult(sslStream, sslStream.SslProtocol, observedFingerprint ?? string.Empty);
        }
        catch (AuthenticationException) when (fingerprintMismatch)
        {
            await sslStream.DisposeAsync().ConfigureAwait(false);
            throw new TlsCertificateMismatchException(
                targetHost,
                pinnedFingerprint ?? string.Empty,
                observedFingerprint ?? string.Empty,
                $"Peringatan Keamanan: Sertifikat TLS komputer {targetHost} berubah dari fingerprint yang tersimpan. Koneksi diblokir untuk mencegah penyadapan (MITM).");
        }
        catch
        {
            await sslStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
