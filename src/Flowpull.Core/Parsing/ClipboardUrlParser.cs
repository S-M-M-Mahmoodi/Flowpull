using System.Text.RegularExpressions;
using Flowpull.Core.Models;

namespace Flowpull.Core.Parsing;

/// <summary>
/// Extracts direct HTTP/HTTPS download URLs from clipboard text with extension filtering.
/// </summary>
public static partial class ClipboardUrlParser
{
    public static IReadOnlyList<string> DefaultExtensions => AppSettings.DefaultClipboardExtensions;

    [GeneratedRegex(@"https?://[^\s<>""'()\[\]{}]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    public static IReadOnlyList<Uri> ExtractDownloadUrls(
        string? clipboardText,
        IEnumerable<string>? allowedExtensions = null,
        bool requireExtensionMatch = true)
    {
        if (string.IsNullOrWhiteSpace(clipboardText))
        {
            return [];
        }

        var normalizedExts = NormalizeExtensions(allowedExtensions ?? DefaultExtensions);
        var results = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in UrlRegex().Matches(clipboardText))
        {
            string candidate = TrimTrailingPunctuation(match.Value);
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            {
                continue;
            }

            if (uri.Scheme is not ("http" or "https"))
            {
                continue;
            }

            if (requireExtensionMatch && !HasAllowedExtension(uri, normalizedExts))
            {
                continue;
            }

            string key = uri.AbsoluteUri;
            if (seen.Add(key))
            {
                results.Add(uri);
            }
        }

        return results;
    }

    public static bool HasAllowedExtension(Uri uri, IEnumerable<string> normalizedExtensions)
    {
        string path;
        try
        {
            path = Uri.UnescapeDataString(uri.AbsolutePath);
        }
        catch
        {
            path = uri.AbsolutePath;
        }

        string fileName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        foreach (string ext in normalizedExtensions)
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && fileName.Length > ext.Length)
            {
                return true;
            }
        }

        return false;
    }

    private static string[] NormalizeExtensions(IEnumerable<string> extensions)
    {
        return extensions
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e =>
            {
                string trimmed = e.Trim().ToLowerInvariant();
                return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(e => e.Length)
            .ToArray();
    }

    private static string TrimTrailingPunctuation(string value)
    {
        return value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '>', '"', '\'');
    }
}

/// <summary>
/// Deduplicates repeated clipboard change notifications so identical text or URLs do not re-prompt.
/// </summary>
public sealed class ClipboardUrlTracker
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _seenUrls = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastClipboardText;

    public IReadOnlyList<Uri> ProcessClipboardText(
        string? clipboardText,
        IEnumerable<string>? allowedExtensions = null,
        bool requireExtensionMatch = true)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(clipboardText) ||
                string.Equals(clipboardText, _lastClipboardText, StringComparison.Ordinal))
            {
                return [];
            }

            _lastClipboardText = clipboardText;
            var extracted = ClipboardUrlParser.ExtractDownloadUrls(clipboardText, allowedExtensions, requireExtensionMatch);
            var fresh = new List<Uri>();

            foreach (var uri in extracted)
            {
                if (_seenUrls.Add(uri.AbsoluteUri))
                {
                    fresh.Add(uri);
                }
            }

            return fresh;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _lastClipboardText = null;
            _seenUrls.Clear();
        }
    }
}
