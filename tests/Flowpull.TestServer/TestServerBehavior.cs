namespace Flowpull.TestServer;

/// <summary>
/// Configures how <see cref="FaultyHttpTestServer"/> responds and injects real-world faults.
/// </summary>
public sealed class TestServerBehavior
{
    public required byte[] Payload { get; init; }
    public bool SupportsRange { get; init; } = true;
    public bool SendContentLengthOn200 { get; init; } = true;
    public string? ETag { get; init; } = "\"v1-etag\"";
    public DateTimeOffset? LastModified { get; init; }
    public string ContentType { get; init; } = "application/octet-stream";
    public string? ContentDispositionFileName { get; init; }

    public string? RedirectFromPath { get; init; }
    public string? RedirectTargetPath { get; init; }
    public int RedirectStatusCode { get; init; } = 302;

    public IReadOnlyDictionary<string, string>? RequiredHeaders { get; init; }

    public (string Username, string Password)? RequiredBasicCredentials { get; init; }
    public (string Username, string Password)? RequiredDigestCredentials { get; init; }
    public string AuthRealm { get; init; } = "FlowpullTest";

    /// <summary>
    /// Optional per-path override invoked with (path, 1-based requestIndex).
    /// Returning a non-zero StatusCode sends that status immediately; returning 0 allows overriding ETag/Payload.
    /// </summary>
    public Func<string, int, (int StatusCode, string? ETag, byte[]? PayloadOverride)?>? PathResponseOverrides { get; init; }

    /// <summary>
    /// Given (1-based requestIndex, rangeStart), returns number of bytes after which to hard-drop the TCP socket,
    /// or null to send normally.
    /// </summary>
    public Func<int, long, int?>? DropAfterBytesSelector { get; init; }

    public int? SwitchETagAfterRequestCount { get; init; }
    public string? SwitchedETag { get; init; } = "\"v2-changed-etag\"";

    public IReadOnlySet<int>? ReturnHtmlContentTypeOnRequests { get; init; }

    public int? BogusOffsetZeroPayloadMaxCount { get; init; }
    public int BogusStatusCode { get; init; } = 206;
    public string BogusPayloadText { get; init; } = "Error: too many connections. Please retry later.";
    public string BogusContentType { get; init; } = "application/octet-stream";
    public bool IncludeBogusContentRange { get; init; } = true;

    public int? MaxConcurrentBeforeThrottle { get; init; }
    public int ThrottleStatusCode { get; init; } = 429;
    public int? RetryAfterSeconds { get; init; }

    public IReadOnlySet<int>? StallRequestIndices { get; init; }

    public int WriteChunkSize { get; init; } = 32_768;
    public int DelayBetweenChunksMs { get; init; }
}
