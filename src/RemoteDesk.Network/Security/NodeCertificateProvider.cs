using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Configuration;

namespace RemoteDesk.Network.Security;

public interface INodeCertificateProvider
{
    X509Certificate2 GetOrCreateServerCertificate();
    string GetFormattedSha256Fingerprint();
}

/// <summary>
/// Generates and persists an offline self-signed X.509 identity certificate for TLS 1.3 LAN encryption.
/// </summary>
public sealed class NodeCertificateProvider : INodeCertificateProvider, IDisposable
{
    private const string PfxPassword = "RemoteDeskLAN-LocalNode-Identity-v1";

    private readonly RemoteDeskOptions _options;
    private readonly ILogger<NodeCertificateProvider> _logger;
    private readonly object _sync = new();
    private X509Certificate2? _cachedCertificate;

    public NodeCertificateProvider(RemoteDeskOptions options, ILogger<NodeCertificateProvider> logger)
    {
        _options = options;
        _logger = logger;
    }

    public X509Certificate2 GetOrCreateServerCertificate()
    {
        lock (_sync)
        {
            if (_cachedCertificate is not null)
            {
                return _cachedCertificate;
            }

            var certDir = Path.Combine(_options.DataDirectory, "certs");
            Directory.CreateDirectory(certDir);
            var pfxPath = Path.Combine(certDir, "node-identity.pfx");

            if (File.Exists(pfxPath))
            {
                try
                {
                    var loaded = LoadPfxForSChannel(File.ReadAllBytes(pfxPath));
                    if (loaded.NotAfter > DateTimeOffset.UtcNow.AddDays(30) && loaded.HasPrivateKey)
                    {
                        _cachedCertificate = loaded;
                        return _cachedCertificate;
                    }

                    loaded.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Existing node certificate could not be loaded; regenerating.");
                }
            }

            var pfxBytes = CreateSelfSignedPfxBytes(_options.DeviceName);
            File.WriteAllBytes(pfxPath, pfxBytes);

            _cachedCertificate = LoadPfxForSChannel(pfxBytes);
            _logger.LogInformation(
                "Generated offline TLS node certificate (SHA-256: {Fingerprint})",
                FormatFingerprint(_cachedCertificate));

            return _cachedCertificate;
        }
    }

    public string GetFormattedSha256Fingerprint()
    {
        var cert = GetOrCreateServerCertificate();
        return FormatFingerprint(cert);
    }

    public static string FormatFingerprint(X509Certificate2 certificate)
    {
        var hash = certificate.GetCertHash(HashAlgorithmName.SHA256);
        return string.Join(':', hash.Select(b => b.ToString("X2")));
    }

    private static byte[] CreateSelfSignedPfxBytes(string deviceName)
    {
        var safeName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
        using var rsa = RSA.Create(2048);

        var request = new CertificateRequest(
            $"CN=RemoteDesk-LAN-{safeName}",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, // Server Authentication
            critical: false));

        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
        return created.Export(X509ContentType.Pfx, PfxPassword);
    }

    private static X509Certificate2 LoadPfxForSChannel(byte[] pfxBytes)
    {
        // UserKeySet + Exportable ensures Windows SChannel can access the private key for TLS 1.3 handshake
        return new X509Certificate2(
            pfxBytes,
            PfxPassword,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _cachedCertificate?.Dispose();
            _cachedCertificate = null;
        }
    }
}
