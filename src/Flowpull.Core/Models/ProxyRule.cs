using Flowpull.Engine.Models;

namespace Flowpull.Core.Models;

/// <summary>
/// Domain/wildcard rule that assigns a proxy automatically when a download matches its pattern.
/// Lower <see cref="Priority"/> values are evaluated first.
/// </summary>
public sealed record ProxyRule(
    Guid Id,
    string Name,
    string Pattern,
    int Priority,
    bool IsEnabled,
    ProxyConfig Proxy,
    DateTimeOffset CreatedUtc);
