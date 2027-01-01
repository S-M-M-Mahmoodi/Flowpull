using Flowpull.Engine.Models;

namespace Flowpull.Engine.Segments;

/// <summary>
/// Coordinates dynamic range segmentation, 4 KiB-aligned work stealing, and completion checks.
/// </summary>
internal sealed class SegmentCoordinator
{
    private const long AlignmentBytes = 4096;

    private readonly Lock _gate = new();
    private readonly List<SegmentSlot> _slots = [];
    private int _nextId;
    private bool _supportsRange;
    private long? _totalLength;

    public bool SupportsRange
    {
        get
        {
            lock (_gate)
            {
                return _supportsRange;
            }
        }
    }

    public long? TotalLength
    {
        get
        {
            lock (_gate)
            {
                return _totalLength;
            }
        }
    }

    public SegmentSlot InitializeFresh(long totalLength)
    {
        if (totalLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength));
        }

        lock (_gate)
        {
            _slots.Clear();
            _nextId = 0;
            _supportsRange = true;
            _totalLength = totalLength;

            if (totalLength == 0)
            {
                var emptySlot = new SegmentSlot(_nextId++, 0, 0, -1, SegmentState.Completed);
                _slots.Add(emptySlot);
                return emptySlot;
            }

            var initial = new SegmentSlot(_nextId++, 0, 0, totalLength - 1, SegmentState.Active);
            _slots.Add(initial);
            return initial;
        }
    }

    public SegmentSlot InitializeUnknownLength(long? knownTotalLength, bool supportsRange = false)
    {
        lock (_gate)
        {
            _slots.Clear();
            _nextId = 0;
            _supportsRange = supportsRange;
            _totalLength = knownTotalLength;

            long end = knownTotalLength.HasValue && knownTotalLength.Value > 0
                ? knownTotalLength.Value - 1
                : -1;
            var state = knownTotalLength == 0 ? SegmentState.Completed : SegmentState.Active;
            var slot = new SegmentSlot(_nextId++, 0, 0, end, state);
            _slots.Add(slot);
            return slot;
        }
    }

    public void InitializeFromCheckpoints(IReadOnlyList<SegmentCheckpoint> checkpoints, long totalLength, bool supportsRange)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        lock (_gate)
        {
            _slots.Clear();
            _nextId = 0;
            _supportsRange = supportsRange;
            _totalLength = totalLength;

            foreach (var cp in checkpoints.OrderBy(c => c.Start))
            {
                var state = cp.End >= 0 && cp.Position > cp.End
                    ? SegmentState.Completed
                    : SegmentState.Pending;
                var slot = new SegmentSlot(cp.Id, cp.Start, cp.Position, cp.End, state);
                _slots.Add(slot);
                _nextId = Math.Max(_nextId, cp.Id + 1);
            }

            if (_slots.Count == 0 && totalLength > 0)
            {
                _slots.Add(new SegmentSlot(_nextId++, 0, 0, totalLength - 1, SegmentState.Pending));
            }
        }
    }

    public bool TryAcquireOrSteal(long minSplitSizeBytes, out SegmentSlot? slot)
    {
        long effectiveMinSplit = Math.Max(minSplitSizeBytes, AlignmentBytes * 2);
        long minHalfSize = Math.Max(effectiveMinSplit / 2, AlignmentBytes);

        lock (_gate)
        {
            // 1. Acquire any pending segment with remaining bytes (prefer largest remaining).
            SegmentSlot? pending = null;
            long pendingRemaining = -1;
            foreach (var s in _slots)
            {
                if (s.State != SegmentState.Pending)
                {
                    continue;
                }

                if (s.IsComplete)
                {
                    s.State = SegmentState.Completed;
                    continue;
                }

                long rem = s.RemainingBytes;
                if (rem < 0 || rem > pendingRemaining)
                {
                    pending = s;
                    pendingRemaining = rem;
                }
            }

            if (pending is not null)
            {
                pending.State = SegmentState.Active;
                slot = pending;
                return true;
            }

            // 2. Otherwise steal half of the largest active ranged segment.
            if (!_supportsRange || !_totalLength.HasValue)
            {
                slot = null;
                return false;
            }

            SegmentSlot? victim = null;
            long largestRemaining = 0;
            long victimEffectivePos = 0;
            long victimEnd = 0;

            foreach (var s in _slots)
            {
                if (s.State != SegmentState.Active || s.IsUnknownLength)
                {
                    continue;
                }

                long effectivePos;
                long end;
                lock (s.SyncRoot)
                {
                    effectivePos = Math.Max(s.Position, s.ReservedPosition);
                    end = s.End;
                }

                long rem = end - effectivePos + 1;
                if (rem >= effectiveMinSplit && rem > largestRemaining)
                {
                    largestRemaining = rem;
                    victim = s;
                    victimEffectivePos = effectivePos;
                    victimEnd = end;
                }
            }

            if (victim is null)
            {
                slot = null;
                return false;
            }

            long rawMid = victimEffectivePos + (largestRemaining / 2);
            long splitStart = AlignUp4K(rawMid);

            // Clamp downward one page if rounding up pushes the right half below minHalfSize.
            if (victimEnd - splitStart + 1 < minHalfSize)
            {
                splitStart -= AlignmentBytes;
            }

            if (!victim.TryShrinkEnd(splitStart, minHalfSize, out long oldEnd))
            {
                slot = null;
                return false;
            }

            var stolen = new SegmentSlot(_nextId++, splitStart, splitStart, oldEnd, SegmentState.Active);
            _slots.Add(stolen);
            slot = stolen;
            return true;
        }
    }

    public void ReleaseSegment(SegmentSlot slot, bool completed)
    {
        lock (_gate)
        {
            slot.RollbackReservation();
            if (completed || slot.IsComplete)
            {
                slot.State = SegmentState.Completed;
            }
            else if (slot.State != SegmentState.Failed)
            {
                slot.State = SegmentState.Pending;
            }
        }
    }

    public void MarkFailed(SegmentSlot slot)
    {
        lock (_gate)
        {
            slot.RollbackReservation();
            slot.State = SegmentState.Failed;
        }
    }

    public long GetDownloadedBytes()
    {
        lock (_gate)
        {
            long total = 0;
            foreach (var s in _slots)
            {
                total += Math.Max(0, s.Position - s.Start);
            }

            return total;
        }
    }

    public long GetRemainingBytes()
    {
        lock (_gate)
        {
            if (!_totalLength.HasValue)
            {
                return -1;
            }

            long remaining = 0;
            foreach (var s in _slots)
            {
                if (s.End >= 0 && !s.IsComplete)
                {
                    remaining += Math.Max(0, s.End - s.Position + 1);
                }
            }

            return remaining;
        }
    }

    public bool HasPendingOrActiveWork()
    {
        lock (_gate)
        {
            foreach (var s in _slots)
            {
                if (s.State is SegmentState.Pending or SegmentState.Active)
                {
                    if (!s.IsComplete)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    public bool AreAllSegmentsCompleted()
    {
        lock (_gate)
        {
            if (_slots.Count == 0)
            {
                return false;
            }

            foreach (var s in _slots)
            {
                if (s.IsUnknownLength)
                {
                    if (s.State != SegmentState.Completed)
                    {
                        return false;
                    }
                }
                else if (!s.IsComplete)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Verifies that all segments form a gapless, non-overlapping cover of [0 .. expectedTotalLength - 1].
    /// </summary>
    public bool VerifyContiguousCoverage(long expectedTotalLength)
    {
        if (expectedTotalLength == 0)
        {
            return true;
        }

        lock (_gate)
        {
            var ordered = _slots.OrderBy(s => s.Start).ToList();
            long expectedNext = 0;

            foreach (var s in ordered)
            {
                if (s.Start != expectedNext)
                {
                    return false;
                }

                if (s.End < s.Start || s.Position <= s.End)
                {
                    return false;
                }

                expectedNext = s.End + 1;
            }

            return expectedNext == expectedTotalLength;
        }
    }

    public IReadOnlyList<SegmentCheckpoint> SnapshotCheckpoints()
    {
        lock (_gate)
        {
            return _slots
                .OrderBy(s => s.Start)
                .Select(s => s.ToCheckpoint())
                .ToList();
        }
    }

    private static long AlignUp4K(long value) => (value + (AlignmentBytes - 1)) & ~(AlignmentBytes - 1);
}
