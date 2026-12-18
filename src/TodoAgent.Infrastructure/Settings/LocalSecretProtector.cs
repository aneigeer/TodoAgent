using System.Security.Cryptography;
using System.Text;
using Serilog;

namespace TodoAgent.Infrastructure.Settings;

/// <summary>
/// Encrypts sensitive local credentials at rest:
/// - Windows: DPAPI (ProtectedData / DataProtectionScope.CurrentUser)
/// - Linux / macOS: AES-256-GCM using a per-user 256-bit key stored in a dedicated 0700 keyring directory
///   with atomic 0600 file creation (zero chmod TOCTOU window).
/// Transparently reads legacy plaintext values and legacy key paths so upgrades never lose credentials.
/// </summary>
public sealed class LocalSecretProtector
{
    private const string DpapiPrefix = "enc:dpapi:v1:";
    private const string AesGcmPrefix = "enc:aesgcm:v1:";
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("TodoAgent.LocalSecrets.v1");

    public const string MasterKeyPathEnvVar = "TODOAGENT_MASTER_KEY_FILE";

    private readonly string _keyringDirectory;
    private readonly string _keyFilePath;
    private readonly string _legacyKeyFilePath;
    private readonly ILogger? _logger;
    private readonly object _keyLock = new();
    private byte[]? _cachedAesKey;

    public LocalSecretProtector(string storageDirectory, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory))
        {
            throw new ArgumentException("Storage directory cannot be empty.", nameof(storageDirectory));
        }

        _logger = logger;
        var overrideKeyPath = Environment.GetEnvironmentVariable(MasterKeyPathEnvVar)?.Trim();
        if (!string.IsNullOrWhiteSpace(overrideKeyPath))
        {
            _keyFilePath = Path.GetFullPath(overrideKeyPath);
            _keyringDirectory = Path.GetDirectoryName(_keyFilePath) ?? storageDirectory;
        }
        else
        {
            _keyringDirectory = Path.Combine(storageDirectory, ".keyring");
            _keyFilePath = Path.Combine(_keyringDirectory, "secret.key");
        }

        _legacyKeyFilePath = Path.Combine(storageDirectory, ".secret.key");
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
                _logger?.Warning(ex, "Failed to decrypt DPAPI-protected local secret; returning empty value.");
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
                    _logger?.Warning("AES-GCM protected secret payload is truncated ({Length} bytes); returning empty value.", combined.Length);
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
                _logger?.Warning(ex, "Failed to decrypt AES-256-GCM local secret; check keyring file {KeyPath}.", _keyFilePath);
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

            // Seamless migration from legacy .secret.key located next to settings.json.
            if (File.Exists(_legacyKeyFilePath))
            {
                var legacyBytes = File.ReadAllBytes(_legacyKeyFilePath);
                if (legacyBytes.Length == 32)
                {
                    WriteKeyAtomically(_keyFilePath, legacyBytes);
                    try { File.Delete(_legacyKeyFilePath); } catch { /* best-effort */ }
                    _cachedAesKey = legacyBytes;
                    return _cachedAesKey;
                }
            }

            var newKey = RandomNumberGenerator.GetBytes(32);
            WriteKeyAtomically(_keyFilePath, newKey);
            _cachedAesKey = newKey;
            return _cachedAesKey;
        }
    }

    private void WriteKeyAtomically(string targetPath, byte[] keyBytes)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_keyringDirectory);
        }
        else
        {
            Directory.CreateDirectory(
                _keyringDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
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
                // Atomic 0600 creation at open(O_CREAT, 0600) time: eliminates chmod TOCTOU window.
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fs = new FileStream(tempPath, options))
            {
                fs.Write(keyBytes, 0, keyBytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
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
