using System.Security.Cryptography;
using System.Text;

namespace TodoAgent.Infrastructure.Settings;

/// <summary>
/// Encrypts sensitive local credentials at rest:
/// - Windows: DPAPI (ProtectedData / DataProtectionScope.CurrentUser)
/// - Linux / macOS: AES-256-GCM using a per-user 256-bit key file with 0600 permissions
/// Transparently reads legacy plaintext values so upgrades never lose credentials.
/// </summary>
public sealed class LocalSecretProtector
{
    private const string DpapiPrefix = "enc:dpapi:v1:";
    private const string AesGcmPrefix = "enc:aesgcm:v1:";
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("TodoAgent.LocalSecrets.v1");

    private readonly string _keyFilePath;
    private readonly object _keyLock = new();
    private byte[]? _cachedAesKey;

    public LocalSecretProtector(string storageDirectory)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory))
        {
            throw new ArgumentException("Storage directory cannot be empty.", nameof(storageDirectory));
        }

        _keyFilePath = Path.Combine(storageDirectory, ".secret.key");
    }

    public static bool IsProtectedValue(string? value) =>
        !string.IsNullOrEmpty(value)
        && (value.StartsWith(DpapiPrefix, StringComparison.Ordinal)
            || value.StartsWith(AesGcmPrefix, StringComparison.Ordinal));

    public string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        if (IsProtectedValue(plaintext))
        {
            return plaintext;
        }

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);

        if (OperatingSystem.IsWindows())
        {
            var cipher = ProtectedData.Protect(plainBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
            return DpapiPrefix + Convert.ToBase64String(cipher);
        }

        var key = GetOrCreateAesKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag, DpapiEntropy);
        }

        var combined = new byte[nonce.Length + tag.Length + cipherBytes.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, combined, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipherBytes, 0, combined, nonce.Length + tag.Length, cipherBytes.Length);
        return AesGcmPrefix + Convert.ToBase64String(combined);
    }

    public string Unprotect(string? storedValue)
    {
        if (string.IsNullOrEmpty(storedValue))
        {
            return string.Empty;
        }

        if (storedValue.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
            {
                return string.Empty;
            }

            try
            {
                var cipher = Convert.FromBase64String(storedValue[DpapiPrefix.Length..]);
                var plain = ProtectedData.Unprotect(cipher, DpapiEntropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return string.Empty;
            }
        }

        if (storedValue.StartsWith(AesGcmPrefix, StringComparison.Ordinal))
        {
            try
            {
                var combined = Convert.FromBase64String(storedValue[AesGcmPrefix.Length..]);
                if (combined.Length < 28)
                {
                    return string.Empty;
                }

                var key = GetOrCreateAesKey();
                var nonce = combined.AsSpan(0, 12);
                var tag = combined.AsSpan(12, 16);
                var cipherBytes = combined.AsSpan(28);
                var plainBytes = new byte[cipherBytes.Length];

                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, cipherBytes, tag, plainBytes, DpapiEntropy);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return string.Empty;
            }
        }

        // Legacy plaintext value: return as-is so the next SaveAsync encrypts it transparently.
        return storedValue;
    }

    private byte[] GetOrCreateAesKey()
    {
        lock (_keyLock)
        {
            if (_cachedAesKey is not null)
            {
                return _cachedAesKey;
            }

            if (File.Exists(_keyFilePath))
            {
                var bytes = File.ReadAllBytes(_keyFilePath);
                if (bytes.Length == 32)
                {
                    _cachedAesKey = bytes;
                    return _cachedAesKey;
                }
            }

            var directory = Path.GetDirectoryName(_keyFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var newKey = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(_keyFilePath, newKey);

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(_keyFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (PlatformNotSupportedException)
                {
                    // Ignore on unsupported filesystems.
                }
            }

            _cachedAesKey = newKey;
            return _cachedAesKey;
        }
    }
}
