using System.Diagnostics;
using Flowpull.Engine.RateLimiting;

namespace Flowpull.Tests;

public sealed class ByteRateLimiterTests
{
    [Fact]
    public async Task AcquireAsync_ThrottlesToConfiguredRate()
    {
        // 128 KiB/s transferring 64 KiB + small initial burst should take ~0.35s - 0.8s.
        var limiter = new ByteRateLimiter(128 * 1024);
        var sw = Stopwatch.StartNew();

        for (int i = 0; i < 8; i++)
        {
            await limiter.AcquireAsync(8 * 1024, CancellationToken.None);
        }

        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 250, $"Expected throttled duration >= 250ms, got {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task UpdateLimit_ToZero_DisablesThrottlingImmediately()
    {
        var limiter = new ByteRateLimiter(1024);
        limiter.UpdateLimit(0);

        var sw = Stopwatch.StartNew();
        await limiter.AcquireAsync(1024 * 1024, CancellationToken.None);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 100);
    }
}
