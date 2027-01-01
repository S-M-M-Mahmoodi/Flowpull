namespace Flowpull.Engine.Models;

/// <summary>
/// Immutable checkpoint representation of a byte-range segment.
/// </summary>
/// <param name="Id">Unique segment identifier within a download.</param>
/// <param name="Start">Inclusive start byte offset.</param>
/// <param name="Position">Next byte offset to be written.</param>
/// <param name="End">Inclusive end byte offset, or -1 if total length is unknown.</param>
/// <param name="State">Current segment state.</param>
public sealed record SegmentCheckpoint(
    int Id,
    long Start,
    long Position,
    long End,
    SegmentState State)
{
    public long Downloaded => Math.Max(0, Position - Start);

    public long Remaining => End < 0 ? -1 : Math.Max(0, End - Position + 1);
}
