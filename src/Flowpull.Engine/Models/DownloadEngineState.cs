namespace Flowpull.Engine.Models;

/// <summary>
/// High-level state of an active download operation inside the engine.
/// </summary>
public enum DownloadEngineState
{
    Probing = 0,
    Downloading = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Canceled = 5
}
