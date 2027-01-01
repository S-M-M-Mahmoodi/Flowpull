using System.Text.RegularExpressions;
using Flowpull.Core.Models;
using Flowpull.Engine.Models;

namespace Flowpull.Core.Proxy;

public sealed record ProxyResolutionResult(
    ProxyConfig Proxy,
    ProxyRule? MatchedRule,
    bool IsManualOverride);

/// <summary>
/// Resolves per-download proxies from explicit override, prioritized domain/wildcard rules,
/// and global default proxy configuration.
/// </summary>
public static class ProxyRuleMatcher
{
    private static readonly char[] PatternSeparators = [';', ',', ' ', '\t', '\r', '\n'];

    public static ProxyResolutionResult Resolve(
        Uri url,
        IEnumerable<ProxyRule> rules,
        ProxyConfig defaultProxy,
        ProxyConfig? manualOverride = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(defaultProxy);

        if (manualOverride is not null)
        {
            manualOverride.Validate();
            return new ProxyResolutionResult(manualOverride, null, IsManualOverride: true);
        }

        string host = url.Host;
        var orderedRules = rules
            .Where(r => r.IsEnabled && !string.IsNullOrWhiteSpace(r.Pattern))
            .OrderBy(r => r.Priority)
            .ThenBy(r => r.CreatedUtc);

        foreach (var rule in orderedRules)
        {
            if (IsHostMatch(host, rule.Pattern))
            {
                rule.Proxy.Validate();
                return new ProxyResolutionResult(rule.Proxy, rule, IsManualOverride: false);
            }
        }

        defaultProxy.Validate();
        return new ProxyResolutionResult(defaultProxy, null, IsManualOverride: false);
    }

    /// <summary>
    /// Tests whether <paramref name="host"/> matches one or more semicolon/comma/whitespace-separated
    /// wildcard patterns (supporting <c>*</c> and <c>?</c>).
    /// </summary>
    public static bool IsHostMatch(string? host, string? patternList)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(patternList))
        {
            return false;
        }

        string normalizedHost = host.Trim().TrimEnd('.');
        string[] patterns = patternList.Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string rawPattern in patterns)
        {
            string pattern = rawPattern.TrimEnd('.');
            if (pattern.Length == 0)
            {
                continue;
            }

            // Support optional URL-like prefixes stripped to host.
            if (pattern.Contains("://", StringComparison.Ordinal))
            {
                int schemeEnd = pattern.IndexOf("://", StringComparison.Ordinal) + 3;
                pattern = pattern[schemeEnd..];
                int slash = pattern.IndexOf('/');
                if (slash >= 0)
                {
                    pattern = pattern[..slash];
                }
            }

            string regexPattern = "^" + Regex.Escape(pattern)
                .Replace("\\*", ".*", StringComparison.Ordinal)
                .Replace("\\?", ".", StringComparison.Ordinal) + "$";

            if (Regex.IsMatch(normalizedHost, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return true;
            }
        }

        return false;
    }
}
