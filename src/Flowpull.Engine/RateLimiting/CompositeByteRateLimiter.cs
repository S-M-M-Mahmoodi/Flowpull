namespace Flowpull.Engine.RateLimiting;

/// <summary>
/// Acquires tokens from both an optional global limiter and an optional per-download limiter.
/// </summary>
public sealed class CompositeByteRateLimiter
{
    private readonly ByteRateLimiter? _global;
    private readonly ByteRateLimiter? _perDownload;

    public CompositeByteRateLimiter(ByteRateLimiter? global, ByteRateLimiter? perDownload)
    {
        _global = global;
        _perDownload = perDownload;
    }

    public int GetRecommendedReadChunkSize(int defaultSize = 65_536)
    {
        int size = defaultSize;
        if (_global is not null)
        {
            size = Math.Min(size, _global.GetRecommendedReadChunkSize(defaultSize));
        }

        if (_perDownload is not null)
        {
            size = Math.Min(size, _perDownload.GetRecommendedReadChunkSize(defaultSize));
        }

        return size;
    }

    public async ValueTask AcquireAsync(int bytes, CancellationToken cancellationToken)
    {
        if (_perDownload is not null)
        {
            await _perDownload.AcquireAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        if (_global is not null)
        {
            await _global.AcquireAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
    }
}
