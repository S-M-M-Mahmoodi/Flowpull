using Flowpull.Engine.Models;

namespace Flowpull.Core.Models;

/// <summary>
/// Input parameters for adding a new download job through <see cref="DownloadManager"/>.
/// </summary>
public sealed record AddDownloadOptions
{
    public required Uri Url { get; init; }
    public string? FileName { get; init; }
    public string? DestinationDirectory { get; init; }
    public Guid? CategoryId { get; init; }
    public Guid? QueueId { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public ProxyConfig? ProxyOverride { get; init; }
    public int? MaxConnections { get; init; }
    public long? PerDownloadRateLimitBytesPerSecond { get; init; }
    public string? ExpectedChecksum { get; init; }
    public bool StartImmediately { get; init; } = true;
}
