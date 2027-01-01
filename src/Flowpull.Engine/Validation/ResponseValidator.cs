using System.Net;
using System.Text;
using Flowpull.Engine.Models;

namespace Flowpull.Engine.Validation;

internal readonly record struct ParsedContentRange(long? Start, long? End, long? TotalLength)
{
    public bool HasRange => Start.HasValue && End.HasValue;
}

internal readonly record struct ValidationResult(bool IsValid, bool IsFatal, string? ErrorCode, string? Reason, string? Warning = null)
{
    public static ValidationResult Ok { get; } = new(true, false, null, null);
    public static ValidationResult OkWithWarning(string warning) => new(true, false, null, null, warning);
    public static ValidationResult Recoverable(string errorCode, string reason) => new(false, false, errorCode, reason);
    public static ValidationResult Fatal(string errorCode, string reason) => new(false, true, errorCode, reason);
}

/// <summary>
/// Anti-corruption validation for HTTP headers and initial response bytes before touching disk.
/// </summary>
internal static class ResponseValidator
{
    private static readonly string[] HtmlMarkers =
    [
        "<!doctype html",
        "<html",
        "<head>",
        "<head ",
        "<title>error",
        "<title>4",
        "<title>5",
        "<body"
    ];

    private static readonly string[] ErrorTextSignatures =
    [
        "too many connections",
        "too many requests",
        "rate limit",
        "connection limit",
        "bandwidth limit",
        "service unavailable",
        "access denied",
        "502 bad gateway",
        "503 service unavailable",
        "504 gateway timeout",
        "429 too many"
    ];

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".csv", ".tsv", ".md", ".json", ".xml", ".html", ".htm", ".yaml", ".yml", ".ini", ".cfg", ".conf"
    };

    public static ParsedContentRange? ParseContentRange(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        string trimmed = headerValue.Trim();
        if (!trimmed.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string spec = trimmed[6..].Trim();
        int slashIndex = spec.IndexOf('/');
        if (slashIndex < 0)
        {
            return null;
        }

        string rangePart = spec[..slashIndex].Trim();
        string totalPart = spec[(slashIndex + 1)..].Trim();

        long? totalLength = null;
        if (totalPart != "*")
        {
            if (!long.TryParse(totalPart, out long parsedTotal) || parsedTotal < 0)
            {
                return null;
            }

            totalLength = parsedTotal;
        }

        if (rangePart == "*")
        {
            return new ParsedContentRange(null, null, totalLength);
        }

        int dashIndex = rangePart.IndexOf('-');
        if (dashIndex <= 0)
        {
            return null;
        }

        if (!long.TryParse(rangePart[..dashIndex].Trim(), out long start) ||
            !long.TryParse(rangePart[(dashIndex + 1)..].Trim(), out long end) ||
            start < 0 || end < start)
        {
            return null;
        }

        if (totalLength.HasValue && end >= totalLength.Value)
        {
            return null;
        }

        return new ParsedContentRange(start, end, totalLength);
    }

    public static string? NormalizeMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return null;
        }

        int semi = contentType.IndexOf(';');
        string media = semi >= 0 ? contentType[..semi] : contentType;
        return media.Trim().ToLowerInvariant();
    }

    public static string? GetETag(HttpResponseMessage response)
    {
        if (response.Headers.ETag is not null)
        {
            return response.Headers.ETag.ToString();
        }

        return response.Headers.TryGetValues("ETag", out var values)
            ? values.FirstOrDefault()?.Trim()
            : null;
    }

    public static (string? Scheme, string? Realm) ParseAuthChallenge(HttpResponseMessage response)
    {
        if (response.Headers.WwwAuthenticate.Count == 0)
        {
            return (null, null);
        }

        // Prefer Digest over Basic if both are offered; otherwise take the first scheme.
        var challenges = response.Headers.WwwAuthenticate;
        var chosen = challenges.FirstOrDefault(h => string.Equals(h.Scheme, "Digest", StringComparison.OrdinalIgnoreCase))
            ?? challenges.FirstOrDefault(h => string.Equals(h.Scheme, "Basic", StringComparison.OrdinalIgnoreCase))
            ?? challenges.FirstOrDefault();

        if (chosen is null)
        {
            return (null, null);
        }

        string? realm = null;
        if (!string.IsNullOrWhiteSpace(chosen.Parameter))
        {
            int idx = chosen.Parameter.IndexOf("realm=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string after = chosen.Parameter[(idx + 6)..].TrimStart();
                if (after.StartsWith('"'))
                {
                    int endQuote = after.IndexOf('"', 1);
                    if (endQuote > 1)
                    {
                        realm = after[1..endQuote];
                    }
                }
                else
                {
                    int comma = after.IndexOf(',');
                    realm = (comma >= 0 ? after[..comma] : after).Trim();
                }
            }
        }

        return (chosen.Scheme, realm);
    }

    public static ValidationResult ValidateResumeProbeHeaders(
        HttpResponseMessage response,
        long requestedStart,
        ResourceMetadata baseline,
        bool allowValidatorChange = false)
    {
        if (!allowValidatorChange)
        {
            // Reject validator changes immediately (fatal) so we never mix bytes from different file versions.
            string? etag = GetETag(response);
            if (!string.IsNullOrWhiteSpace(baseline.ETag) &&
                !string.IsNullOrWhiteSpace(etag) &&
                !string.Equals(baseline.ETag, etag, StringComparison.Ordinal))
            {
                return ValidationResult.Fatal(
                    DownloadErrorCodes.ETagMismatch,
                    $"ETag changed from '{baseline.ETag}' to '{etag}'.");
            }

            if (string.IsNullOrWhiteSpace(baseline.ETag) &&
                baseline.LastModified.HasValue &&
                response.Content.Headers.LastModified.HasValue &&
                baseline.LastModified.Value != response.Content.Headers.LastModified.Value)
            {
                return ValidationResult.Fatal(
                    DownloadErrorCodes.ResourceChanged,
                    $"Last-Modified changed from '{baseline.LastModified:O}' to '{response.Content.Headers.LastModified:O}'.");
            }
        }

        if (requestedStart > 0 && response.StatusCode != HttpStatusCode.PartialContent)
        {
            return ValidationResult.Recoverable(
                DownloadErrorCodes.InvalidContentRange,
                $"Expected 206 Partial Content for offset {requestedStart}, got {(int)response.StatusCode}.");
        }

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            string? crHeader = response.Content.Headers.TryGetValues("Content-Range", out var vals)
                ? vals.FirstOrDefault()
                : response.Content.Headers.ContentRange?.ToString();

            var parsed = ParseContentRange(crHeader);
            if (!parsed.HasValue || !parsed.Value.HasRange)
            {
                return ValidationResult.Recoverable(
                    DownloadErrorCodes.InvalidContentRange,
                    $"Missing or malformed Content-Range header: '{crHeader}'.");
            }

            if (parsed.Value.Start != requestedStart)
            {
                return ValidationResult.Recoverable(
                    DownloadErrorCodes.InvalidContentRange,
                    $"Expected Content-Range start {requestedStart}, got {parsed.Value.Start}.");
            }

            if (baseline.TotalLength.HasValue &&
                parsed.Value.TotalLength.HasValue &&
                parsed.Value.TotalLength.Value != baseline.TotalLength.Value)
            {
                return ValidationResult.Fatal(
                    DownloadErrorCodes.ResourceChanged,
                    $"Resource total length changed from {baseline.TotalLength.Value} to {parsed.Value.TotalLength.Value}.");
            }
        }

        return CheckContentTypeSwitch(response, baseline);
    }

    public static ValidationResult ValidateSecondaryResponseHeaders(
        HttpResponseMessage response,
        long requestedStart,
        ResourceMetadata baseline,
        bool allowValidatorChange = false)
    {
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            return ValidationResult.Recoverable(
                DownloadErrorCodes.InvalidContentRange,
                $"Expected 206 Partial Content for segment at {requestedStart}, got {(int)response.StatusCode}.");
        }

        if (!allowValidatorChange)
        {
            string? etag = GetETag(response);
            if (!string.IsNullOrWhiteSpace(baseline.ETag) &&
                !string.IsNullOrWhiteSpace(etag) &&
                !string.Equals(baseline.ETag, etag, StringComparison.Ordinal))
            {
                return ValidationResult.Fatal(
                    DownloadErrorCodes.ETagMismatch,
                    $"ETag changed mid-download from '{baseline.ETag}' to '{etag}'.");
            }

            if (string.IsNullOrWhiteSpace(baseline.ETag) &&
                baseline.LastModified.HasValue &&
                response.Content.Headers.LastModified.HasValue &&
                baseline.LastModified.Value != response.Content.Headers.LastModified.Value)
            {
                return ValidationResult.Fatal(
                    DownloadErrorCodes.ResourceChanged,
                    $"Last-Modified changed mid-download from '{baseline.LastModified:O}' to '{response.Content.Headers.LastModified:O}'.");
            }
        }

        string? crHeader = response.Content.Headers.ContentRange?.ToString();
        var parsed = ParseContentRange(crHeader);
        if (!parsed.HasValue || !parsed.Value.HasRange)
        {
            return ValidationResult.Recoverable(
                DownloadErrorCodes.InvalidContentRange,
                $"Missing or invalid Content-Range header: '{crHeader}'.");
        }

        if (parsed.Value.Start != requestedStart)
        {
            return ValidationResult.Recoverable(
                DownloadErrorCodes.InvalidContentRange,
                $"Content-Range start mismatch: requested {requestedStart}, got {parsed.Value.Start}.");
        }

        if (baseline.TotalLength.HasValue &&
            parsed.Value.TotalLength.HasValue &&
            parsed.Value.TotalLength.Value != baseline.TotalLength.Value)
        {
            return ValidationResult.Fatal(
                DownloadErrorCodes.ResourceChanged,
                $"Total length mismatch: expected {baseline.TotalLength.Value}, got {parsed.Value.TotalLength.Value}.");
        }

        return CheckContentTypeSwitch(response, baseline);
    }

    public static ValidationResult ValidateInitialPayloadBytes(
        ReadOnlySpan<byte> buffer,
        bool reachedEof,
        long requestedStart,
        string? responseContentType,
        ResourceMetadata? baseline,
        Uri url,
        long? expectedTotalLength)
    {
        if (buffer.IsEmpty)
        {
            return ValidationResult.Ok;
        }

        string? normalizedType = NormalizeMediaType(responseContentType);
        string? baselineType = NormalizeMediaType(baseline?.ContentType);
        bool urlExpectsText = HasTextExtension(url);
        string urlExt = Path.GetExtension(url.AbsolutePath);
        bool hasNonTextExtension = !string.IsNullOrEmpty(urlExt) && !urlExpectsText && !HasHtmlExtension(url);

        // Respect text/html responses when the URL has no conflicting binary extension (e.g. https://example.com/, /about).
        bool expectsHtml = string.Equals(baselineType, "text/html", StringComparison.Ordinal) ||
                           string.Equals(baselineType, "application/xhtml+xml", StringComparison.Ordinal) ||
                           HasHtmlExtension(url) ||
                           (baselineType is null && !hasNonTextExtension && !urlExpectsText &&
                            (string.Equals(normalizedType, "text/html", StringComparison.Ordinal) ||
                             string.Equals(normalizedType, "application/xhtml+xml", StringComparison.Ordinal)));

        bool expectsTextOrHtml = IsTextOrMarkupMediaType(baselineType) ||
                                 urlExpectsText ||
                                 expectsHtml ||
                                 (baselineType is null && !hasNonTextExtension && IsTextOrMarkupMediaType(normalizedType));

        // Inspect at most the first 1024 bytes for disguised HTML/plain-text error payloads.
        int inspectLength = Math.Min(buffer.Length, 1024);
        ReadOnlySpan<byte> sample = buffer[..inspectLength];

        if (!IsMostlyPrintableText(sample))
        {
            return ValidationResult.Ok;
        }

        string text = Encoding.UTF8.GetString(sample).TrimStart();
        string lower = text.ToLowerInvariant();

        // Check for HTML error pages when caller does not expect HTML.
        if (!expectsHtml)
        {
            foreach (string marker in HtmlMarkers)
            {
                // Legitimate small text/log/json files may mention "<body" or "<head>" inline.
                // Only reject full-document prefixes on text-extension initial responses.
                if (urlExpectsText && requestedStart == 0 &&
                    marker is not ("<!doctype html" or "<html"))
                {
                    continue;
                }

                if (lower.StartsWith(marker, StringComparison.Ordinal) ||
                    (lower.Contains(marker, StringComparison.Ordinal) && (!expectsTextOrHtml || requestedStart > 0 || reachedEof)))
                {
                    return ValidationResult.Recoverable(
                        DownloadErrorCodes.CorruptPayloadDetected,
                        $"Detected disguised HTML payload ('{marker}') instead of binary content.");
                }
            }
        }

        // Check for plain-text server throttling/error messages disguised as 200/206 payloads.
        bool checkErrorSignatures = !expectsTextOrHtml ||
                                    (expectedTotalLength.HasValue && expectedTotalLength.Value >= 4096 && reachedEof && buffer.Length < 4096);

        if (checkErrorSignatures)
        {
            foreach (string sig in ErrorTextSignatures)
            {
                if (lower.Contains(sig, StringComparison.Ordinal))
                {
                    return ValidationResult.Recoverable(
                        DownloadErrorCodes.CorruptPayloadDetected,
                        $"Detected disguised server error payload containing '{sig}'.");
                }
            }
        }
        else if (requestedStart == 0 &&
                 reachedEof &&
                 buffer.Length > 0 &&
                 buffer.Length < 4096 &&
                 string.IsNullOrEmpty(urlExt) &&
                 string.Equals(normalizedType, "text/plain", StringComparison.Ordinal))
        {
            foreach (string sig in ErrorTextSignatures)
            {
                if (lower.Contains(sig, StringComparison.Ordinal))
                {
                    return ValidationResult.OkWithWarning(
                        $"Downloaded a short plain-text response containing '{sig}'. Verify the file is not a server error message.");
                }
            }
        }

        return ValidationResult.Ok;
    }

    public static string? ExtractFileName(HttpResponseMessage response, Uri finalUrl)
    {
        var cd = response.Content.Headers.ContentDisposition;
        string? raw = cd?.FileNameStar ?? cd?.FileName;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            raw = raw.Trim().Trim('"');
            return SanitizeFileName(raw);
        }

        string path = Uri.UnescapeDataString(finalUrl.AbsolutePath);
        string segment = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(segment) ? null : SanitizeFileName(segment);
    }

    private static ValidationResult CheckContentTypeSwitch(HttpResponseMessage response, ResourceMetadata baseline)
    {
        string? baselineType = NormalizeMediaType(baseline.ContentType);
        string? currentType = NormalizeMediaType(response.Content.Headers.ContentType?.MediaType);

        if (string.IsNullOrWhiteSpace(baselineType) || string.IsNullOrWhiteSpace(currentType))
        {
            return ValidationResult.Ok;
        }

        if (!IsTextOrMarkupMediaType(baselineType) &&
            (currentType is "text/html" or "application/xhtml+xml" or "text/plain"))
        {
            return ValidationResult.Recoverable(
                DownloadErrorCodes.ContentTypeMismatch,
                $"Unexpected Content-Type switch from '{baselineType}' to '{currentType}'.");
        }

        return ValidationResult.Ok;
    }

    private static bool IsTextOrMarkupMediaType(string? mediaType) =>
        !string.IsNullOrWhiteSpace(mediaType) &&
        (mediaType.StartsWith("text/", StringComparison.Ordinal) ||
         mediaType is "application/xhtml+xml" or "application/json" or "application/xml");

    private static bool HasTextExtension(Uri url)
    {
        string ext = Path.GetExtension(url.AbsolutePath);
        return !string.IsNullOrEmpty(ext) && TextExtensions.Contains(ext);
    }

    private static bool HasHtmlExtension(Uri url)
    {
        string ext = Path.GetExtension(url.AbsolutePath);
        return ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".htm", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".xhtml", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMostlyPrintableText(ReadOnlySpan<byte> sample)
    {
        int printable = 0;
        foreach (byte b in sample)
        {
            if (b == 0)
            {
                return false;
            }

            if ((b >= 0x20 && b <= 0x7E) || b is (byte)'\r' or (byte)'\n' or (byte)'\t')
            {
                printable++;
            }
        }

        return printable * 100 >= sample.Length * 85;
    }

    private static string? SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string sanitized = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? null : sanitized;
    }
}
