namespace Flowpull.Engine.Models;

/// <summary>
/// Context passed when the engine encounters an expired or rejected download link (e.g. HTTP 403/410).
/// </summary>
public sealed record LinkRefreshContext(
    Guid DownloadId,
    Uri CurrentUrl,
    int HttpStatusCode,
    bool IsSecondaryWorker);

/// <summary>
/// Replacement link details returned from a link-refresh handler.
/// </summary>
public sealed record LinkRefreshResult(
    Uri Url,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// Context passed when the engine receives an HTTP authentication challenge (401 or 403 with WWW-Authenticate).
/// </summary>
public sealed record CredentialsRequestContext(
    Guid DownloadId,
    Uri Url,
    int HttpStatusCode,
    string? AuthScheme,
    string? Realm);

/// <summary>
/// Credentials supplied by a user or store in response to an HTTP authentication challenge.
/// </summary>
public sealed record CredentialsPromptResult(
    string Username,
    string Password,
    bool SaveForSite = false);

/// <summary>
/// Detailed outcome of a lightweight metadata probe including HTTP status and authentication challenge info.
/// </summary>
public sealed record ProbeMetadataResult(
    ResourceMetadata? Metadata,
    int? StatusCode,
    string? AuthScheme = null,
    string? Realm = null);
