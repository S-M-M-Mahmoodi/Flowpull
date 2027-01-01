using Flowpull.Engine.Models;

namespace Flowpull.Engine.Segments;

/// <summary>
/// Thread-safe mutable byte-range segment owned by at most one worker at a time.
/// Boundary shrinking via work stealing respects in-flight reservations so writes never overlap.
/// </summary>
internal sealed class SegmentSlot
{
    private long _position;
    private long _reservedPosition;
    private long _end;
    private int _state;

    public SegmentSlot(int id, long start, long position, long end, SegmentState state)
    {
        Id = id;
        Start = start;
        _position = position;
        _reservedPosition = position;
        _end = end;
        _state = (int)state;
    }

    public int Id { get; }
    public long Start { get; }

    /// <summary>
    /// Tiny synchronization object protecting boundary/reservation transitions.
    /// NEVER hold this lock across awaits or I/O.
    /// </summary>
    public Lock SyncRoot { get; } = new();

    public long Position => Interlocked.Read(ref _position);

    public long ReservedPosition => Interlocked.Read(ref _reservedPosition);

    public long EffectivePosition => Math.Max(Position, ReservedPosition);

    public long End => Interlocked.Read(ref _end);

    public SegmentState State
    {
        get => (SegmentState)Volatile.Read(ref _state);
        set => Volatile.Write(ref _state, (int)value);
    }

    public bool IsUnknownLength => End < 0;

    public bool IsComplete
    {
        get
        {
            long end = End;
            return end >= 0 && Position > end;
        }
    }

    public long RemainingBytes
    {
        get
        {
            lock (SyncRoot)
            {
                if (_end < 0)
                {
                    return -1;
                }

                long effective = Math.Max(_position, _reservedPosition);
                return Math.Max(0, _end - effective + 1);
            }
        }
    }

    /// <summary>
    /// Reserves up to <paramref name="requestedBytes"/> starting at the current committed position.
    /// Returns false if the segment boundary has already been reached (e.g. shrunk by a stealer).
    /// </summary>
    public bool TryReserveWrite(int requestedBytes, out long writeOffset, out int grantedBytes)
    {
        lock (SyncRoot)
        {
            if (requestedBytes <= 0)
            {
                writeOffset = _position;
                grantedBytes = 0;
                return false;
            }

            if (_end >= 0 && _position > _end)
            {
                writeOffset = _position;
                grantedBytes = 0;
                return false;
            }

            writeOffset = _position;
            long maxAllowed = _end < 0 ? requestedBytes : Math.Min(requestedBytes, _end - _position + 1);
            grantedBytes = (int)maxAllowed;
            if (grantedBytes <= 0)
            {
                return false;
            }

            Interlocked.Exchange(ref _reservedPosition, _position + grantedBytes);
            return true;
        }
    }

    /// <summary>
    /// Commits a completed write advancing both committed and reserved positions.
    /// </summary>
    public void CommitWrite(long newPosition)
    {
        lock (SyncRoot)
        {
            if (newPosition > _position)
            {
                Interlocked.Exchange(ref _position, newPosition);
            }

            Interlocked.Exchange(ref _reservedPosition, _position);
        }
    }

    /// <summary>
    /// Releases an in-flight write reservation if a write failed or was canceled before committing.
    /// </summary>
    public void RollbackReservation()
    {
        lock (SyncRoot)
        {
            Interlocked.Exchange(ref _reservedPosition, _position);
        }
    }

    /// <summary>
    /// Atomically shrinks the segment end inside <see cref="SyncRoot"/> if the proposed split
    /// leaves valid non-overlapping space beyond both committed and reserved positions.
    /// </summary>
    public bool TryShrinkEnd(long splitStart, long minTailSize, out long previousEnd)
    {
        lock (SyncRoot)
        {
            previousEnd = _end;
            if (_end < 0)
            {
                return false;
            }

            long effective = Math.Max(_position, _reservedPosition);
            long leftBytes = splitStart - effective;
            long rightBytes = _end - splitStart + 1;
            if (leftBytes < minTailSize || rightBytes < minTailSize)
            {
                return false;
            }

            Interlocked.Exchange(ref _end, splitStart - 1);
            return true;
        }
    }

    public SegmentCheckpoint ToCheckpoint()
    {
        lock (SyncRoot)
        {
            return new SegmentCheckpoint(Id, Start, _position, _end, State);
        }
    }
}
