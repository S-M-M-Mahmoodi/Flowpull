namespace Flowpull.Engine.Models;

/// <summary>
/// Outcome of a <see cref="DownloadEngine.DownloadAsync"/> execution.
/// </summary>
public sealed record DownloadResult(
    bool Succeeded,
    string FinalPath,
    long BytesWritten,
    ResourceMetadata? Metadata,
    string? ErrorCode,
    string? ErrorMessage,
    IReadOnlyList<SegmentCheckpoint> FinalSegments,
    string? Warning = null);
