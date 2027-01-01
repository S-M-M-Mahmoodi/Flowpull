using Flowpull.Engine.Models;
using Flowpull.Engine.Segments;

namespace Flowpull.Tests;

public sealed class SegmentCoordinatorTests
{
    [Fact]
    public void TryAcquireOrSteal_SplitsAt4KiBAlignedMidpointWithoutOverlap()
    {
        var coordinator = new SegmentCoordinator();
        long total = 2 * 1024 * 1024; // 2 MiB
        var first = coordinator.InitializeFresh(total);

        bool stole = coordinator.TryAcquireOrSteal(512 * 1024, out var second);

        Assert.True(stole);
        Assert.NotNull(second);
        Assert.Equal(0, second!.Start % 4096);
        Assert.Equal(second.Start - 1, first.End);
        Assert.Equal(total - 1, second.End);
    }

    [Fact]
    public void TryAcquireOrSteal_RespectsReservedInFlightWrite()
    {
        var coordinator = new SegmentCoordinator();
        long total = 1024 * 1024; // 1 MiB
        var first = coordinator.InitializeFresh(total);

        // Simulate an in-flight write covering [0 .. 400_000).
        Assert.True(first.TryReserveWrite(400_000, out long offset, out int granted));
        Assert.Equal(0, offset);
        Assert.Equal(400_000, granted);

        bool stole = coordinator.TryAcquireOrSteal(256 * 1024, out var second);

        Assert.True(stole);
        Assert.NotNull(second);
        Assert.True(second!.Start >= 400_000, $"Expected split start >= 400000, got {second.Start}.");
        Assert.Equal(second.Start - 1, first.End);

        // Victim commits its reserved write cleanly.
        first.CommitWrite(offset + granted);
        Assert.Equal(400_000, first.Position);
    }

    [Fact]
    public void TryAcquireOrSteal_RefusesSplitBelowMinSplitSize()
    {
        var coordinator = new SegmentCoordinator();
        coordinator.InitializeFresh(400 * 1024);

        bool stole = coordinator.TryAcquireOrSteal(512 * 1024, out var second);

        Assert.False(stole);
        Assert.Null(second);
    }

    [Fact]
    public void VerifyContiguousCoverage_DetectsGapsAndAcceptsValidCover()
    {
        var coordinator = new SegmentCoordinator();
        var s0 = coordinator.InitializeFresh(1024 * 1024);
        Assert.True(coordinator.TryAcquireOrSteal(256 * 1024, out var s1));
        Assert.NotNull(s1);

        s0.CommitWrite(s0.End + 1);
        Assert.False(coordinator.VerifyContiguousCoverage(1024 * 1024));

        s1!.CommitWrite(s1.End + 1);
        coordinator.ReleaseSegment(s0, true);
        coordinator.ReleaseSegment(s1, true);
        Assert.True(coordinator.VerifyContiguousCoverage(1024 * 1024));
    }

    [Fact]
    public void InitializeFromCheckpoints_PreservesCompletedSegments()
    {
        var coordinator = new SegmentCoordinator();
        var cps = new List<SegmentCheckpoint>
        {
            new(0, 0, 524_288, 524_287, SegmentState.Completed),
            new(1, 524_288, 700_000, 1_048_575, SegmentState.Pending)
        };

        coordinator.InitializeFromCheckpoints(cps, 1_048_576, supportsRange: true);

        Assert.True(coordinator.TryAcquireOrSteal(256 * 1024, out var resumed));
        Assert.NotNull(resumed);
        Assert.Equal(1, resumed!.Id);
        Assert.Equal(700_000, resumed.Position);
        Assert.Equal(1_048_575, resumed.End);
    }
}
