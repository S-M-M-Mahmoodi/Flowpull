using System.Security.Cryptography;
using System.Text;

namespace Flowpull.Core.Security;

/// <summary>
/// Abstraction for encrypting sensitive persisted fields (such as proxy passwords and HTTP headers/cookies).
/// Uses Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>) on Windows and a safe no-op fallback elsewhere.
/// </summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string? Unprotect(string storedValue);
}

/// <summary>
/// Cross-platform fallback used on non-Windows hosts or isolated tests without DPAPI.
/// </summary>
public sealed class NoOpSecretProtector : ISecretProtector
{
    public string Protect(string plaintext) => plaintext;

    public string? Unprotect(string storedValue) =>
        storedValue.StartsWith(DpapiSecretProtector.Prefix, StringComparison.Ordinal)
            ? null
            : storedValue;
}

/// <summary>
/// Encrypts secrets with Windows DPAPI scoped to the current user account.
/// Values are tagged with <see cref="Prefix"/> so legacy v1.0.0 plaintext rows remain readable.
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    public const string Prefix = "dpapi:v1:";

    public string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        if (plaintext.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return plaintext;
        }

        if (!OperatingSystem.IsWindows())
        {
            return plaintext;
        }

        try
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
            byte[] cipherBytes = ProtectedData.Protect(plainBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(cipherBytes);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            // Never block startup or migration if the OS DPAPI profile cannot encrypt right now.
            return plaintext;
        }
    }

    public string? Unprotect(string storedValue)
    {
        if (string.IsNullOrEmpty(storedValue))
        {
            return string.Empty;
        }

        if (!storedValue.StartsWith(Prefix, StringComparison.Ordinal))
        {
            // Backward compatibility: legacy v1.0.0 plaintext value.
            return storedValue;
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            string base64 = storedValue[Prefix.Length..];
            byte[] cipherBytes = Convert.FromBase64String(base64);
            byte[] plainBytes = ProtectedData.Unprotect(cipherBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or PlatformNotSupportedException)
        {
            // Corrupt or undecryptable cipher must never crash startup or queries.
            return null;
        }
    }
}

public static class SecretProtectorFactory
{
    public static ISecretProtector CreateDefault() =>
        OperatingSystem.IsWindows() ? new DpapiSecretProtector() : new NoOpSecretProtector();
}
