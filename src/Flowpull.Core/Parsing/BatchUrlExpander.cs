using System.Text.RegularExpressions;

namespace Flowpull.Core.Parsing;

public sealed record BatchExpansionResult(
    IReadOnlyList<Uri> Urls,
    bool WasTruncated,
    IReadOnlyList<string> Errors);

public sealed record BatchPatternRange(
    string Start,
    string End,
    int Step = 1,
    int ZeroPadWidth = 0);

/// <summary>
/// Expands inline numeric/alpha bracket patterns (e.g. <c>[01-10]</c>, <c>[001-010:2]</c>, <c>[a-z]</c>),
/// wildcard <c>*</c> patterns, and plain <c>.txt</c> URL lists.
/// </summary>
public static partial class BatchUrlExpander
{
    public const int DefaultMaxUrls = 10_000;

    [GeneratedRegex(@"\[([^\[\]:\-]+)-([^\[\]:]+)(?::(\d+))?\]", RegexOptions.CultureInvariant)]
    private static partial Regex InlineRangeRegex();

    public static BatchExpansionResult ExpandInlinePattern(string? patternUrl, int maxUrls = DefaultMaxUrls)
    {
        if (string.IsNullOrWhiteSpace(patternUrl))
        {
            return new BatchExpansionResult([], false, ["Pattern URL is empty."]);
        }

        int limit = Math.Max(1, maxUrls);
        string input = patternUrl.Trim();
        MatchCollection matches = InlineRangeRegex().Matches(input);

        if (matches.Count == 0)
        {
            return ValidateSingle(input);
        }

        var segments = new List<string[]>();
        var errors = new List<string>();

        foreach (Match match in matches)
        {
            string startToken = match.Groups[1].Value.Trim();
            string endToken = match.Groups[2].Value.Trim();
            int step = 1;
            if (match.Groups[3].Success && (!int.TryParse(match.Groups[3].Value, out step) || step <= 0))
            {
                errors.Add($"Invalid step in range '{match.Value}'.");
                continue;
            }

            if (!TryGenerateSequence(startToken, endToken, step, zeroPadWidth: 0, limit + 1, out var seq, out string? error))
            {
                errors.Add(error ?? $"Invalid range '{match.Value}'.");
                return new BatchExpansionResult([], false, errors);
            }

            segments.Add(seq);
        }

        if (errors.Count > 0)
        {
            return new BatchExpansionResult([], false, errors);
        }

        // Build literal pieces around each match.
        var literals = new string[matches.Count + 1];
        int cursor = 0;
        for (int i = 0; i < matches.Count; i++)
        {
            literals[i] = input[cursor..matches[i].Index];
            cursor = matches[i].Index + matches[i].Length;
        }

        literals[matches.Count] = input[cursor..];

        var urls = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool truncated = false;

        void Recurse(int depth, string prefix)
        {
            if (truncated)
            {
                return;
            }

            if (depth == segments.Count)
            {
                string candidate = prefix + literals[depth];
                if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    if (seen.Add(uri.AbsoluteUri))
                    {
                        if (urls.Count >= limit)
                        {
                            truncated = true;
                            return;
                        }

                        urls.Add(uri);
                    }
                }
                else
                {
                    errors.Add($"Expanded value is not a valid HTTP/HTTPS URL: '{candidate}'.");
                }

                return;
            }

            string lit = literals[depth];
            foreach (string value in segments[depth])
            {
                Recurse(depth + 1, prefix + lit + value);
                if (truncated)
                {
                    return;
                }
            }
        }

        Recurse(0, string.Empty);
        return new BatchExpansionResult(urls, truncated, errors);
    }

    public static BatchExpansionResult ExpandWildcardPattern(
        string? wildcardUrl,
        BatchPatternRange range,
        int maxUrls = DefaultMaxUrls)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (string.IsNullOrWhiteSpace(wildcardUrl))
        {
            return new BatchExpansionResult([], false, ["Wildcard URL is empty."]);
        }

        if (!wildcardUrl.Contains('*', StringComparison.Ordinal))
        {
            return new BatchExpansionResult([], false, ["Wildcard URL must contain '*'."]);
        }

        int limit = Math.Max(1, maxUrls);
        if (!TryGenerateSequence(range.Start, range.End, range.Step, range.ZeroPadWidth, limit + 1, out var values, out string? error))
        {
            return new BatchExpansionResult([], false, [error ?? "Invalid range."]);
        }

        var urls = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        bool truncated = false;

        foreach (string val in values)
        {
            string expanded = wildcardUrl.Trim().Replace("*", val, StringComparison.Ordinal);
            if (!Uri.TryCreate(expanded, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                errors.Add($"Expanded value is not a valid HTTP/HTTPS URL: '{expanded}'.");
                continue;
            }

            if (seen.Add(uri.AbsoluteUri))
            {
                if (urls.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                urls.Add(uri);
            }
        }

        return new BatchExpansionResult(urls, truncated, errors);
    }

    public static BatchExpansionResult ParseUrlList(string? content, int maxUrls = DefaultMaxUrls)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new BatchExpansionResult([], false, []);
        }

        int limit = Math.Max(1, maxUrls);
        var urls = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        bool truncated = false;

        using var reader = new StringReader(content);
        string? line;
        int lineNumber = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            int remaining = limit - urls.Count;
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }

            var expanded = InlineRangeRegex().IsMatch(trimmed)
                ? ExpandInlinePattern(trimmed, remaining)
                : ValidateSingle(trimmed);

            foreach (string err in expanded.Errors)
            {
                errors.Add($"Line {lineNumber}: {err}");
            }

            foreach (var uri in expanded.Urls)
            {
                if (seen.Add(uri.AbsoluteUri))
                {
                    if (urls.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }

                    urls.Add(uri);
                }
            }

            if (expanded.WasTruncated || truncated)
            {
                truncated = true;
                break;
            }
        }

        return new BatchExpansionResult(urls, truncated, errors);
    }

    public static async Task<BatchExpansionResult> ParseUrlListFileAsync(
        string filePath,
        int maxUrls = DefaultMaxUrls,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string content = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        return ParseUrlList(content, maxUrls);
    }

    private static BatchExpansionResult ValidateSingle(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            return new BatchExpansionResult([uri], false, []);
        }

        return new BatchExpansionResult([], false, [$"Invalid HTTP/HTTPS URL: '{value}'."]);
    }

    private static bool TryGenerateSequence(
        string startToken,
        string endToken,
        int step,
        int zeroPadWidth,
        int maxItems,
        out string[] sequence,
        out string? error)
    {
        sequence = [];
        error = null;

        if (step <= 0)
        {
            error = "Step must be a positive integer.";
            return false;
        }

        if (int.TryParse(startToken, out int startNum) && int.TryParse(endToken, out int endNum))
        {
            int padWidth = zeroPadWidth > 0 ? zeroPadWidth : InferZeroPadWidth(startToken, endToken);
            int dir = startNum <= endNum ? 1 : -1;
            var list = new List<string>();
            for (long current = startNum; dir > 0 ? current <= endNum : current >= endNum; current += dir * step)
            {
                list.Add(padWidth > 0 ? current.ToString($"D{padWidth}") : current.ToString());
                if (list.Count >= maxItems)
                {
                    break;
                }
            }

            sequence = [.. list];
            return true;
        }

        if (startToken.Length == 1 && endToken.Length == 1 &&
            char.IsAsciiLetter(startToken[0]) && char.IsAsciiLetter(endToken[0]))
        {
            char s = startToken[0];
            char e = endToken[0];
            if (char.IsUpper(s) != char.IsUpper(e))
            {
                error = $"Alpha range endpoints must share case: '{startToken}-{endToken}'.";
                return false;
            }

            int dir = s <= e ? 1 : -1;
            var list = new List<string>();
            for (int c = s; dir > 0 ? c <= e : c >= e; c += dir * step)
            {
                list.Add(((char)c).ToString());
                if (list.Count >= maxItems)
                {
                    break;
                }
            }

            sequence = [.. list];
            return true;
        }

        error = $"Unsupported range endpoints: '{startToken}-{endToken}'.";
        return false;
    }

    private static int InferZeroPadWidth(string startToken, string endToken)
    {
        bool startPadded = startToken.Length > 1 && startToken[0] == '0';
        bool endPadded = endToken.Length > 1 && endToken[0] == '0';
        return startPadded || endPadded ? Math.Max(startToken.Length, endToken.Length) : 0;
    }
}
