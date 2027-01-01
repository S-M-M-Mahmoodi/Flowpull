using System.Diagnostics;

namespace Flowpull.Engine.RateLimiting;

/// <summary>
/// Thread-safe monotonic token-bucket byte rate limiter with live dynamic limit updates.
/// </summary>
public sealed class ByteRateLimiter
{
    private readonly Lock _gate = new();
    private long _bytesPerSecond;
    private double _availableTokens;
    private long _lastTimestamp;
    private double _burstCapacity;

    public ByteRateLimiter(long bytesPerSecond = 0)
    {
        _lastTimestamp = Stopwatch.GetTimestamp();
        UpdateLimit(bytesPerSecond);
    }

    public long BytesPerSecond => Volatile.Read(ref _bytesPerSecond);

    /// <summary>
    /// Updates the rate limit dynamically. Values &lt;= 0 disable throttling.
    /// </summary>
    public void UpdateLimit(long bytesPerSecond)
    {
        long normalized = bytesPerSecond <= 0 ? 0 : bytesPerSecond;
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();
            RefillLocked(now);
            Volatile.Write(ref _bytesPerSecond, normalized);
            if (normalized == 0)
            {
                _burstCapacity = 0;
                _availableTokens = 0;
            }
            else
            {
                // Keep burst small (0.25s, clamped 4 KiB .. 256 KiB) so throttling is smooth and accurate.
                _burstCapacity = Math.Clamp(normalized * 0.25, 4096, 262_144);
                _availableTokens = Math.Min(_availableTokens, _burstCapacity);
                if (_availableTokens <= 0)
                {
                    _availableTokens = Math.Min(normalized * 0.1, _burstCapacity);
                }
            }
        }
    }

    /// <summary>
    /// Recommends a read buffer size suited to the current limit so low bandwidth caps throttle smoothly.
    /// </summary>
    public int GetRecommendedReadChunkSize(int defaultSize = 65_536)
    {
        long limit = BytesPerSecond;
        if (limit <= 0)
        {
            return defaultSize;
        }

        // Target ~8 chunks per second, clamped to [1024, defaultSize].
        long target = limit / 8;
        return (int)Math.Clamp(target, 1024, defaultSize);
    }

    /// <summary>
    /// Waits asynchronously until <paramref name="bytes"/> tokens are available.
    /// </summary>
    public ValueTask AcquireAsync(int bytes, CancellationToken cancellationToken)
    {
        if (bytes <= 0)
        {
            return ValueTask.CompletedTask;
        }

        long limit = Volatile.Read(ref _bytesPerSecond);
        if (limit <= 0)
        {
            return ValueTask.CompletedTask;
        }

        return AcquireSlowAsync(bytes, cancellationToken);
    }

    private async ValueTask AcquireSlowAsync(int bytes, CancellationToken cancellationToken)
    {
        int remaining = bytes;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TimeSpan delay = TimeSpan.Zero;
            lock (_gate)
            {
                long limit = Volatile.Read(ref _bytesPerSecond);
                if (limit <= 0)
                {
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                RefillLocked(now);

                int slice = (int)Math.Min(remaining, Math.Max(1, _burstCapacity));
                if (_availableTokens >= slice)
                {
                    _availableTokens -= slice;
                    remaining -= slice;
                    continue;
                }

                double deficit = slice - _availableTokens;
                _availableTokens -= slice;
                remaining -= slice;

                double waitSeconds = deficit / limit;
                delay = waitSeconds > 0
                    ? TimeSpan.FromSeconds(Math.Min(waitSeconds, 2.0))
                    : TimeSpan.Zero;
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void RefillLocked(long nowTimestamp)
    {
        long elapsedTicks = nowTimestamp - _lastTimestamp;
        if (elapsedTicks <= 0)
        {
            return;
        }

        _lastTimestamp = nowTimestamp;
        long limit = Volatile.Read(ref _bytesPerSecond);
        if (limit <= 0)
        {
            return;
        }

        double elapsedSeconds = (double)elapsedTicks / Stopwatch.Frequency;
        double added = elapsedSeconds * limit;
        _availableTokens = Math.Min(_burstCapacity, _availableTokens + added);
    }
}
