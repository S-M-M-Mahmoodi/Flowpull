namespace Flowpull.Engine.Models;

/// <summary>
/// Periodic progress snapshot emitted by <see cref="DownloadEngine"/>.
/// </summary>
public sealed record DownloadProgressSnapshot(
    Guid DownloadId,
    DownloadEngineState State,
    long? TotalBytes,
    long DownloadedBytes,
    double BytesPerSecond,
    TimeSpan? EstimatedTimeRemaining,
    int ActiveWorkers,
    int TargetWorkers,
    IReadOnlyList<SegmentCheckpoint> Segments,
    ResourceMetadata? Metadata,
    string? LastWarning = null);
