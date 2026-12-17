using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Generates a self-signed ECDSA P-256 TLS certificate for the embedded Kestrel LAN sync host
/// and computes its canonical SHA-256 fingerprint for client-side certificate pinning.
/// </summary>
internal static class LanTlsCertificateHelper
{
    public static (X509Certificate2 Certificate, string Sha256Fingerprint) CreateSelfSignedServerCertificate(
        DateTimeOffset now)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            "CN=TodoAgent LAN Sync Host",
            ecdsa,
            HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));

        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);

        foreach (var ip in LanNetworkHelper.GetBindableIpAddresses())
        {
            if (!IPAddress.IsLoopback(ip))
            {
                sanBuilder.AddIpAddress(ip);
            }
        }

        request.CertificateExtensions.Add(sanBuilder.Build());

        using var ephemeral = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(2));
        var pfxBytes = ephemeral.Export(X509ContentType.Pfx);
        var storageFlags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet
            : X509KeyStorageFlags.Exportable;
        var cert = new X509Certificate2(pfxBytes, (string?)null, storageFlags);
        var fingerprint = ComputeSha256Fingerprint(cert);
        return (cert, fingerprint);
    }

    public static string ComputeSha256Fingerprint(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }
}
