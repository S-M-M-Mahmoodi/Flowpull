using Flowpull.Engine.Models;

namespace Flowpull.Core.Models;

/// <summary>
/// Persisted download job metadata and current state.
/// </summary>
public sealed record DownloadJob(
    Guid Id,
    Uri Url,
    Uri? FinalUrl,
    string DestinationPath,
    string TempFilePath,
    string FileName,
    Guid CategoryId,
    Guid QueueId,
    DownloadStatus Status,
    long? TotalBytes,
    long DownloadedBytes,
    bool SupportsRange,
    string? ETag,
    DateTimeOffset? LastModified,
    string? ContentType,
    IReadOnlyDictionary<string, string> Headers,
    ProxyConfig Proxy,
    bool IsProxyOverridden,
    int MaxConnections,
    long PerDownloadRateLimitBytesPerSecond,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset? CompletedUtc,
    int SortOrder,
    PauseReason PauseReason = PauseReason.None,
    bool FileNameUserSpecified = false,
    string? ExpectedChecksum = null,
    string? ComputedChecksum = null,
    ChecksumStatus ChecksumStatus = ChecksumStatus.None,
    string? WarningMessage = null)
{
    public ResourceMetadata? ToKnownMetadata()
    {
        if (FinalUrl is null && !TotalBytes.HasValue && string.IsNullOrWhiteSpace(ETag) && !LastModified.HasValue)
        {
            return null;
        }

        return new ResourceMetadata(
            FinalUrl ?? Url,
            TotalBytes,
            SupportsRange,
            ETag,
            LastModified,
            ContentType,
            FileName);
    }
}
