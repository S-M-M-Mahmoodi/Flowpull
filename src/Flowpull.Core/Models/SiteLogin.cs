namespace Flowpull.Core.Models;

/// <summary>
/// Persisted HTTP Basic/Digest credentials scoped to a host/wildcard/path pattern.
/// Passwords are encrypted at rest via <see cref="Security.ISecretProtector"/>.
/// </summary>
public sealed record SiteLogin(
    Guid Id,
    string Name,
    string HostPattern,
    string Username,
    string Password,
    bool IsEnabled,
    DateTimeOffset CreatedUtc);
