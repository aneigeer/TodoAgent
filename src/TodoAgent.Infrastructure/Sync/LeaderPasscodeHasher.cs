using System.Security.Cryptography;

namespace TodoAgent.Infrastructure.Sync;

/// <summary>
/// Salted PBKDF2-SHA256 verifier for the local Leader management passcode (never stores plaintext).
/// </summary>
public static class LeaderPasscodeHasher
{
    private const string Prefix = "pbkdf2-sha256";
    private const int Iterations = 100_000;
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;
    public const int MinPasscodeLength = 4;

    public static string HashPasscode(string passcode)
    {
        if (string.IsNullOrWhiteSpace(passcode) || passcode.Trim().Length < MinPasscodeLength)
        {
            throw new ArgumentException($"领导口令至少需要 {MinPasscodeLength} 位字符。", nameof(passcode));
        }

        var normalized = passcode.Trim();
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(normalized, salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        return $"{Prefix}:{Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPasscode(string? passcode, string? storedHash)
    {
        if (string.IsNullOrWhiteSpace(passcode) || string.IsNullOrWhiteSpace(storedHash))
        {
            return false;
        }

        var parts = storedHash.Split(':', StringSplitOptions.None);
        if (parts.Length != 4 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[1], out var iterations) || iterations < 10_000)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expectedHash = Convert.FromBase64String(parts[3]);
            var actualHash = Rfc2898DeriveBytes.Pbkdf2(
                passcode.Trim(),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expectedHash.Length);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string GenerateSessionToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
