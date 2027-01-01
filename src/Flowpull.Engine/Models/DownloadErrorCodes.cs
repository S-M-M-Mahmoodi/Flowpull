namespace Flowpull.Engine.Models;

/// <summary>
/// Stable error codes returned by <see cref="DownloadEngine"/>.
/// </summary>
public static class DownloadErrorCodes
{
    public const string ETagMismatch = "ETagMismatch";
    public const string ResourceChanged = "ResourceChanged";
    public const string ContentTypeMismatch = "ContentTypeMismatch";
    public const string CorruptPayloadDetected = "CorruptPayloadDetected";
    public const string InvalidContentRange = "InvalidContentRange";
    public const string DiskFull = "DiskFull";
    public const string AccessDenied = "AccessDenied";
    public const string InvalidPath = "InvalidPath";
    public const string AuthenticationRequired = "AuthenticationRequired";
    public const string LinkExpired = "LinkExpired";
    public const string HttpError = "HttpError";
    public const string MaxRetriesExceeded = "MaxRetriesExceeded";
    public const string Paused = "Paused";
    public const string Canceled = "Canceled";
}
