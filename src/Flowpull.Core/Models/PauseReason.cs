namespace Flowpull.Core.Models;

/// <summary>
/// Tracks why a download entered <see cref="DownloadStatus.Paused"/> so the scheduler
/// never resumes downloads that the user explicitly paused.
/// </summary>
public enum PauseReason
{
    None = 0,
    User = 1,
    Schedule = 2,
    Interrupted = 3
}
