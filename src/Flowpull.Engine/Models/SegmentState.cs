namespace Flowpull.Engine.Models;

/// <summary>
/// Lifecycle state of an individual segment slot.
/// </summary>
public enum SegmentState
{
    Pending = 0,
    Active = 1,
    Completed = 2,
    Failed = 3
}
