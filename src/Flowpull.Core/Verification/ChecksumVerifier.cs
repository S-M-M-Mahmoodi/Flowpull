using System.Security.Cryptography;
using Flowpull.Core.Models;

namespace Flowpull.Core.Verification;

/// <summary>
/// Parses, computes, and verifies SHA-256 and MD5 checksums for downloaded files.
/// </summary>
public static class ChecksumVerifier
{
    private const int StreamBufferSize = 128 * 1024;

    public static bool TryParseExpectedChecksum(
        string? rawInput,
        out ChecksumAlgorithm algorithm,
        out string canonicalValue,
        out string normalizedHex,
        out string? errorMessage)
    {
        algorithm = ChecksumAlgorithm.None;
        canonicalValue = string.Empty;
        normalizedHex = string.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            errorMessage = "Checksum value is empty.";
            return false;
        }

        string trimmed = rawInput.Trim();
        string hexPart = trimmed;

        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("sha-256:", StringComparison.OrdinalIgnoreCase))
        {
            algorithm = ChecksumAlgorithm.Sha256;
            hexPart = trimmed[(trimmed.IndexOf(':') + 1)..].Trim();
        }
        else if (trimmed.StartsWith("md5:", StringComparison.OrdinalIgnoreCase))
        {
            algorithm = ChecksumAlgorithm.Md5;
            hexPart = trimmed[4..].Trim();
        }

        // Allow optional whitespace or hyphens between hex groups copied from release pages.
        string cleanedHex = new string(hexPart.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToLowerInvariant();
        if (cleanedHex.Length == 0 || !cleanedHex.All(IsHexDigit))
        {
            errorMessage = "Checksum must contain only hexadecimal characters (0-9, a-f).";
            return false;
        }

        if (algorithm == ChecksumAlgorithm.None)
        {
            algorithm = cleanedHex.Length switch
            {
                64 => ChecksumAlgorithm.Sha256,
                32 => ChecksumAlgorithm.Md5,
                _ => ChecksumAlgorithm.None
            };
        }

        if (algorithm == ChecksumAlgorithm.Sha256 && cleanedHex.Length != 64)
        {
            errorMessage = "SHA-256 checksum must be exactly 64 hexadecimal characters.";
            return false;
        }

        if (algorithm == ChecksumAlgorithm.Md5 && cleanedHex.Length != 32)
        {
            errorMessage = "MD5 checksum must be exactly 32 hexadecimal characters.";
            return false;
        }

        if (algorithm == ChecksumAlgorithm.None)
        {
            errorMessage = "Expected a 64-character SHA-256 or 32-character MD5 hexadecimal checksum.";
            return false;
        }

        string prefix = algorithm == ChecksumAlgorithm.Sha256 ? "sha256" : "md5";
        normalizedHex = cleanedHex;
        canonicalValue = $"{prefix}:{cleanedHex}";
        return true;
    }

    public static async Task<string> ComputeFileHashAsync(
        string filePath,
        ChecksumAlgorithm algorithm,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (algorithm is not (ChecksumAlgorithm.Sha256 or ChecksumAlgorithm.Md5))
        {
            throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unsupported checksum algorithm.");
        }

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            StreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        byte[] hash = algorithm == ChecksumAlgorithm.Sha256
            ? await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)
            : await MD5.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);

        string prefix = algorithm == ChecksumAlgorithm.Sha256 ? "sha256" : "md5";
        return $"{prefix}:{Convert.ToHexStringLower(hash)}";
    }

    public static async Task<ChecksumVerificationResult> VerifyFileAsync(
        string filePath,
        string expectedChecksum,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseExpectedChecksum(expectedChecksum, out var algorithm, out string canonicalExpected, out string _, out string? error))
        {
            return new ChecksumVerificationResult(ChecksumStatus.Error, ChecksumAlgorithm.None, expectedChecksum, null, error);
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new ChecksumVerificationResult(
                ChecksumStatus.FileMissing,
                algorithm,
                canonicalExpected,
                null,
                "Downloaded file could not be found on disk.");
        }

        try
        {
            string computed = await ComputeFileHashAsync(filePath, algorithm, cancellationToken).ConfigureAwait(false);
            bool matches = string.Equals(canonicalExpected, computed, StringComparison.OrdinalIgnoreCase);
            return new ChecksumVerificationResult(
                matches ? ChecksumStatus.Verified : ChecksumStatus.Mismatch,
                algorithm,
                canonicalExpected,
                computed,
                matches ? "Checksum verified successfully." : "Checksum mismatch: file may be corrupted or modified.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ChecksumVerificationResult(
                ChecksumStatus.Error,
                algorithm,
                canonicalExpected,
                null,
                $"Checksum verification failed: {ex.Message}");
        }
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}
