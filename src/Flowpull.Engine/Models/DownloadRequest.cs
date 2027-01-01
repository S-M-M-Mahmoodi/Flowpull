using Flowpull.Engine.RateLimiting;

namespace Flowpull.Engine.Models;

/// <summary>
/// Complete request parameters for a single download execution.
/// </summary>
public sealed record DownloadRequest
{
    public const long DefaultMinSplitSizeBytes = 512 * 1024;
    public const int DefaultMaxConnections = 8;
    public const int DefaultInitialConnections = 4;

    public Guid Id { get; init; } = Guid.NewGuid();
    public required Uri Url { get; init; }
    public required string DestinationPath { get; init; }
    public string? TempFilePath { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public ProxyConfig Proxy { get; init; } = ProxyConfig.Direct;
    public int MaxConnections { get; init; } = DefaultMaxConnections;
    public int InitialConnections { get; init; } = DefaultInitialConnections;
    public long MinSplitSizeBytes { get; init; } = DefaultMinSplitSizeBytes;
    public long PerDownloadRateLimitBytesPerSecond { get; init; }
    public ByteRateLimiter? PerDownloadRateLimiter { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan AdaptiveEvaluationInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxRetriesPerSegment { get; init; } = 8;
    public int MaxRedirects { get; init; } = 10;
    public IReadOnlyList<SegmentCheckpoint>? ResumeSegments { get; init; }
    public ResourceMetadata? KnownMetadata { get; init; }
    public Func<IReadOnlyList<SegmentCheckpoint>, ResourceMetadata?, CancellationToken, ValueTask>? OnCheckpointAsync { get; init; }

    /// <summary>
    /// Future extension hook (e.g. Link Refresh for expired signed URLs).
    /// Returns a replacement URL if refresh succeeds, or null otherwise.
    /// </summary>
    public Func<Uri, int, CancellationToken, ValueTask<Uri?>>? OnLinkRefreshRequestedAsync { get; init; }

    public int GetEffectiveMaxConnections() => Math.Clamp(MaxConnections, 1, 32);

    public int GetEffectiveInitialConnections() => Math.Clamp(InitialConnections, 1, GetEffectiveMaxConnections());

    public string GetEffectiveTempFilePath() =>
        string.IsNullOrWhiteSpace(TempFilePath)
            ? DestinationPath + ".flowpart"
            : TempFilePath;
}
