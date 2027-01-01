namespace Flowpull.Engine.Models;

/// <summary>
/// Metadata discovered during the initial single-GET probe.
/// </summary>
public sealed record ResourceMetadata(
    Uri FinalUrl,
    long? TotalLength,
    bool SupportsRange,
    string? ETag,
    DateTimeOffset? LastModified,
    string? ContentType,
    string? SuggestedFileName);
