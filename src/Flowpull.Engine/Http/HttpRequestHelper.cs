using System.Net;
using System.Net.Http.Headers;

namespace Flowpull.Engine.Http;

internal static class HttpRequestHelper
{
    private static readonly HashSet<string> SensitiveRedirectHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Cookie",
        "Proxy-Authorization"
    };

    public static async Task<(HttpResponseMessage Response, Uri FinalUri)> SendWithRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        long? rangeStart,
        long? rangeEnd,
        IReadOnlyDictionary<string, string>? customHeaders,
        int maxRedirects,
        CancellationToken cancellationToken)
    {
        Uri currentUri = initialUri;
        bool dropSensitiveHeaders = false;

        for (int redirectCount = 0; ; redirectCount++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);

            if (rangeStart.HasValue)
            {
                request.Headers.Range = rangeEnd.HasValue
                    ? new RangeHeaderValue(rangeStart.Value, rangeEnd.Value)
                    : new RangeHeaderValue(rangeStart.Value, null);
            }

            if (customHeaders is not null)
            {
                foreach (var (name, value) in customHeaders)
                {
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    if (name.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (dropSensitiveHeaders && SensitiveRedirectHeaders.Contains(name))
                    {
                        continue;
                    }

                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }

            var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!IsRedirect(response.StatusCode))
            {
                return (response, currentUri);
            }

            if (redirectCount >= maxRedirects)
            {
                return (response, currentUri);
            }

            Uri? location = response.Headers.Location;
            if (location is null)
            {
                return (response, currentUri);
            }

            Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!IsSameHostOrSubdomain(currentUri.Host, nextUri.Host))
            {
                dropSensitiveHeaders = true;
            }

            response.Dispose();
            currentUri = nextUri;
        }
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsSameHostOrSubdomain(string originalHost, string nextHost)
    {
        if (string.Equals(originalHost, nextHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return nextHost.EndsWith("." + originalHost, StringComparison.OrdinalIgnoreCase) ||
               originalHost.EndsWith("." + nextHost, StringComparison.OrdinalIgnoreCase);
    }
}
