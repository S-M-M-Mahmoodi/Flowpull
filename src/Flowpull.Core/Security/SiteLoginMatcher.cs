using System.Text;
using System.Text.RegularExpressions;
using Flowpull.Core.Models;

namespace Flowpull.Core.Security;

/// <summary>
/// Matches saved site logins against download URLs while preventing overly broad wildcard credential leaks.
/// </summary>
public static class SiteLoginMatcher
{
    public static bool IsValidHostPattern(string? rawPattern)
    {
        if (string.IsNullOrWhiteSpace(rawPattern))
        {
            return false;
        }

        string pattern = NormalizePattern(rawPattern, out string hostPart, out _);
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(hostPart))
        {
            return false;
        }

        // Refuse bare wildcards such as "*" or "*.*" so credentials cannot leak to every domain.
        string stripped = hostPart.Replace("*", string.Empty, StringComparison.Ordinal)
                                  .Replace("?", string.Empty, StringComparison.Ordinal)
                                  .Replace(".", string.Empty, StringComparison.Ordinal);
        return stripped.Length > 0;
    }

    public static SiteLogin? FindBestMatch(Uri url, IEnumerable<SiteLogin> logins)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(logins);

        string targetHost = url.Host.Trim().TrimEnd('.');
        string targetPath = string.IsNullOrEmpty(url.AbsolutePath) ? "/" : url.AbsolutePath;

        SiteLogin? best = null;
        int bestScore = -1;

        foreach (var login in logins)
        {
            if (!login.IsEnabled || !IsValidHostPattern(login.HostPattern))
            {
                continue;
            }

            NormalizePattern(login.HostPattern, out string hostPattern, out string? pathPrefix);
            if (!MatchesHost(targetHost, hostPattern, out bool isExactHost))
            {
                continue;
            }

            int pathLength = 0;
            if (!string.IsNullOrEmpty(pathPrefix))
            {
                if (!targetPath.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                pathLength = pathPrefix.Length;
            }

            // Rank exact host matches above wildcard matches, then prefer longer path prefix and more specific host.
            int score = (isExactHost ? 100_000 : 0) + (pathLength * 100) + hostPattern.Length;
            if (score > bestScore)
            {
                bestScore = score;
                best = login;
            }
        }

        return best;
    }

    public static string CreateBasicAuthorizationHeader(string username, string password)
    {
        string raw = $"{username}:{password}";
        return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
    }

    private static string NormalizePattern(string rawPattern, out string hostPart, out string? pathPrefix)
    {
        string trimmed = rawPattern.Trim();
        int schemeIdx = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            trimmed = trimmed[(schemeIdx + 3)..];
        }

        int slashIdx = trimmed.IndexOf('/');
        if (slashIdx >= 0)
        {
            hostPart = trimmed[..slashIdx].Trim().TrimEnd('.');
            string rawPath = trimmed[slashIdx..].Trim();
            int queryIdx = rawPath.IndexOfAny(['?', '#']);
            if (queryIdx >= 0)
            {
                rawPath = rawPath[..queryIdx];
            }

            pathPrefix = string.IsNullOrEmpty(rawPath) || rawPath == "/" ? null : rawPath;
        }
        else
        {
            hostPart = trimmed.TrimEnd('.');
            pathPrefix = null;
        }

        // Strip optional :port suffix from host pattern.
        if (!hostPart.StartsWith('[') && hostPart.Count(c => c == ':') == 1)
        {
            int colonIdx = hostPart.IndexOf(':');
            if (int.TryParse(hostPart[(colonIdx + 1)..], out _))
            {
                hostPart = hostPart[..colonIdx];
            }
        }

        return string.IsNullOrEmpty(pathPrefix) ? hostPart : $"{hostPart}{pathPrefix}";
    }

    private static bool MatchesHost(string targetHost, string hostPattern, out bool isExactHost)
    {
        isExactHost = !hostPattern.Contains('*') && !hostPattern.Contains('?');
        if (isExactHost)
        {
            return string.Equals(targetHost, hostPattern, StringComparison.OrdinalIgnoreCase);
        }

        string regexPattern = "^" + Regex.Escape(hostPattern)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";

        return Regex.IsMatch(targetHost, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
