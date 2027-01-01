namespace Flowpull.Core.Models;

public enum ChecksumAlgorithm
{
    None = 0,
    Sha256 = 1,
    Md5 = 2
}

public enum ChecksumStatus
{
    None = 0,
    Pending = 1,
    Verifying = 2,
    Verified = 3,
    Mismatch = 4,
    FileMissing = 5,
    Error = 6
}

public sealed record ChecksumVerificationResult(
    ChecksumStatus Status,
    ChecksumAlgorithm Algorithm,
    string? ExpectedChecksum,
    string? ComputedChecksum,
    string? Message = null);
