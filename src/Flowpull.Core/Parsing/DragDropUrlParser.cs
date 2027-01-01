using System.Net;
using System.Text.RegularExpressions;

namespace Flowpull.Core.Parsing;

/// <summary>
/// Extracts deduplicated HTTP/HTTPS download URLs from drag-and-drop payloads (text, HTML anchors,
/// UniformResourceLocator, and Windows .url shortcut contents).
/// </summary>
public static partial class DragDropUrlParser
{
    [GeneratedRegex(@"https?://[^\s<>""'()\[\]{}]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"href\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrefRegex();

    public static IReadOnlyList<Uri> ExtractUrls(
        string? text = null,
        string? html = null,
        string? uniformResourceLocator = null)
    {
        var results = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            string candidate = WebUtility.HtmlDecode(raw).Trim().TrimEnd('\0')
                .TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '>', '"', '\'');
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            {
                return;
            }

            if (uri.Scheme is not ("http" or "https"))
            {
                return;
            }

            if (seen.Add(uri.AbsoluteUri))
            {
                results.Add(uri);
            }
        }

        if (!string.IsNullOrWhiteSpace(uniformResourceLocator))
        {
            foreach (string line in uniformResourceLocator.Split(['\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                TryAdd(line);
            }
        }

        if (!string.IsNullOrWhiteSpace(html))
        {
            foreach (Match m in HrefRegex().Matches(html))
            {
                TryAdd(m.Groups[1].Value);
            }
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            foreach (Match m in UrlRegex().Matches(text))
            {
                TryAdd(m.Value);
            }
        }

        return results;
    }

    public static Uri? ExtractUrlFromShortcutContent(string? iniContent)
    {
        if (string.IsNullOrWhiteSpace(iniContent))
        {
            return null;
        }

        foreach (string rawLine in iniContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
            {
                string val = line[4..].Trim();
                if (Uri.TryCreate(val, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    return uri;
                }
            }
        }

        return null;
    }
}
