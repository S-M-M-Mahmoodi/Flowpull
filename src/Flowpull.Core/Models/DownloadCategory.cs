namespace Flowpull.Core.Models;

/// <summary>
/// File-type category controlling automatic classification and optional destination subdirectory.
/// </summary>
public sealed record DownloadCategory(
    Guid Id,
    string Name,
    string? SaveDirectory,
    IReadOnlyList<string> Extensions,
    bool IsDefault = false);
