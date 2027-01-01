using System.Net;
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
    public NetworkCredential? Credentials { get; init; }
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
    /// Hook invoked on expired/rejected signed URLs (HTTP 403 without WWW-Authenticate or 410).
    /// Returns a replacement URL (and optional updated headers) if refresh succeeds, or null otherwise.
    /// </summary>
    public Func<LinkRefreshContext, CancellationToken, ValueTask<LinkRefreshResult?>>? OnLinkRefreshRequestedAsync { get; init; }

    /// <summary>
    /// Hook invoked when the server returns an HTTP authentication challenge (401 or 403 with WWW-Authenticate).
    /// </summary>
    public Func<CredentialsRequestContext, CancellationToken, ValueTask<CredentialsPromptResult?>>? OnCredentialsRequestedAsync { get; init; }

    public int GetEffectiveMaxConnections() => Math.Clamp(MaxConnections, 1, 32);

    public int GetEffectiveInitialConnections() => Math.Clamp(InitialConnections, 1, GetEffectiveMaxConnections());

    public string GetEffectiveTempFilePath() =>
        string.IsNullOrWhiteSpace(TempFilePath)
            ? DestinationPath + ".flowpart"
            : TempFilePath;
}
