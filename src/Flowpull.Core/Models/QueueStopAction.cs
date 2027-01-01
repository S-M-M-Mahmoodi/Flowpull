namespace Flowpull.Core.Models;

/// <summary>
/// Action executed when a scheduled queue leaves its active time window.
/// </summary>
public enum QueueStopAction
{
    None = 0,
    Pause = 1
}
