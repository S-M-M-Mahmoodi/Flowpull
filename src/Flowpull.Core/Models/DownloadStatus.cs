namespace Flowpull.Core.Models;

/// <summary>
/// Persisted lifecycle state of a download job managed by Flowpull.
/// </summary>
public enum DownloadStatus
{
    Queued = 0,
    Probing = 1,
    Downloading = 2,
    Paused = 3,
    Completed = 4,
    Failed = 5,
    Canceled = 6
}
