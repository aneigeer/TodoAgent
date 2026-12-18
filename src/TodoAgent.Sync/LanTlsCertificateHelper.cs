using System.Net;
using System.Text;
using TodoAgent.Infrastructure.Settings;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Loads or generates a self-signed ECDSA P-256 TLS certificate for the embedded Kestrel LAN sync host,
/// optionally persisting it to disk (e.g. <c>lan-sync-cert.pfx</c>) so client SHA-256 certificate pinning
/// survives host restarts.
/// </summary>
internal static class LanTlsCertificateHelper
{
    public static (X509Certificate2 Certificate, string Sha256Fingerprint) LoadOrCreateServerCertificate(
        DateTimeOffset now,
        string? pfxPath = null)
    {
        var storageFlags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable;
        var protector = string.IsNullOrWhiteSpace(pfxPath) ? null
            : new LocalSecretProtector(Path.GetDirectoryName(Path.GetFullPath(pfxPath))!);

        if (!string.IsNullOrWhiteSpace(pfxPath) && File.Exists(pfxPath))
        {
            try
            {
                var stored = File.ReadAllBytes(pfxPath);
                var storedText = Encoding.UTF8.GetString(stored);
                var encrypted = LocalSecretProtector.IsProtectedValue(storedText);
                var existingBytes = encrypted
                    ? Convert.FromBase64String(protector!.Unprotect(storedText))
                    : stored;
                if (encrypted && existingBytes.Length == 0)
                {
                    throw new InvalidOperationException("无法解密本机同步证书，请使用创建证书的系统账户启动。");
                }

                using var importedCert = new X509Certificate2(existingBytes, (string?)null, storageFlags);
                CryptographicOperations.ZeroMemory(existingBytes);
                var existingCert = new X509Certificate2(importedCert);
                if (existingCert.HasPrivateKey
                    && existingCert.NotBefore.ToUniversalTime() <= now.UtcDateTime.AddMinutes(5)
                    && existingCert.NotAfter.ToUniversalTime() > now.UtcDateTime.AddDays(7))
                {
                    try
                    {
                        if (!encrypted)
                        {
                            PersistProtectedPfx(pfxPath, importedCert, protector!);
                        }
                        return (existingCert, ComputeSha256Fingerprint(existingCert));
                    }
                    catch
                    {
                        existingCert.Dispose();
                        throw;
                    }
                }

                existingCert.Dispose();
            }
            catch (CryptographicException)
            {
                // Corrupt or unreadable PFX; regenerate below.
            }
            catch (IOException)
            {
                // Fallback to regenerating below.
            }
        }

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

        // LAN clients authenticate by the certificate pin, which remains valid when DHCP changes the address.
        request.CertificateExtensions.Add(sanBuilder.Build());

        using var ephemeral = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(2));
        if (protector is not null)
        {
            PersistProtectedPfx(pfxPath!, ephemeral, protector);
        }

        var bundle = ephemeral.Export(X509ContentType.Pfx);
        try
        {
            var cert = new X509Certificate2(bundle, (string?)null, storageFlags);
            return (cert, ComputeSha256Fingerprint(cert));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bundle);
        }
    }

    private static void PersistProtectedPfx(string path, X509Certificate2 certificate, LocalSecretProtector protector)
    {
        var bytes = certificate.Export(X509ContentType.Pfx);
        try
        {
            var protectedValue = protector.Protect(Convert.ToBase64String(bytes));
            PersistPfxSecurely(path, Encoding.UTF8.GetBytes(protectedValue));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static string ComputeSha256Fingerprint(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    private static void PersistPfxSecurely(string pfxPath, byte[] pfxBytes)
    {
        var directory = Path.GetDirectoryName(pfxPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = pfxPath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fs = new FileStream(tempPath, options))
            {
                fs.Write(pfxBytes, 0, pfxBytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, pfxPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best-effort */ }
            }
        }
    }
}
