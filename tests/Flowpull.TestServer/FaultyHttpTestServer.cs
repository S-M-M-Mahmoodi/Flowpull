using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Flowpull.TestServer;

/// <summary>
/// Configurable local raw HTTP/1.1 test server that simulates Range downloads, redirects,
/// TCP drops, ETag switches, Content-Type switches, 429/503 throttling, stalled workers,
/// and bogus disguised text payloads.
/// </summary>
public sealed class FaultyHttpTestServer : IAsyncDisposable
{
    private readonly TestServerBehavior _behavior;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentBag<Task> _clientTasks = [];

    private int _totalRequests;
    private int _headRequestCount;
    private int _activeRequests;
    private int _maxObservedConcurrency;
    private int _bogusServedCount;

    public FaultyHttpTestServer(TestServerBehavior behavior)
    {
        _behavior = behavior;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUri = new Uri($"http://127.0.0.1:{Port}/");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }
    public Uri BaseUri { get; }
    public int TotalRequests => Volatile.Read(ref _totalRequests);
    public int HeadRequestCount => Volatile.Read(ref _headRequestCount);
    public int MaxObservedConcurrency => Volatile.Read(ref _maxObservedConcurrency);
    public ConcurrentQueue<(long Start, long? End)> RangesRequested { get; } = new();
    public ConcurrentQueue<Dictionary<string, string>> ReceivedHeaders { get; } = new();
    public ConcurrentQueue<string> RequestPaths { get; } = new();

    public Uri GetFileUri(string path = "/file.bin") => new(BaseUri, path);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            client.NoDelay = true;
            _clientTasks.Add(Task.Run(() => HandleClientAsync(client)));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (NetworkStream stream = client.GetStream())
        {
            try
            {
                var (method, path, headers) = await ReadHttpRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                if (method is null || path is null)
                {
                    return;
                }

                int reqIndex = Interlocked.Increment(ref _totalRequests);
                if (method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _headRequestCount);
                }

                RequestPaths.Enqueue(path);
                ReceivedHeaders.Enqueue(headers);

                int currentActive = Interlocked.Increment(ref _activeRequests);
                UpdateMaxConcurrency(currentActive);
                try
                {
                    // Check redirect first.
                    if (!string.IsNullOrEmpty(_behavior.RedirectFromPath) &&
                        !string.IsNullOrEmpty(_behavior.RedirectTargetPath) &&
                        path.Equals(_behavior.RedirectFromPath, StringComparison.OrdinalIgnoreCase))
                    {
                        await SendSimpleResponseAsync(
                            stream,
                            _behavior.RedirectStatusCode,
                            "Found",
                            [($"Location", _behavior.RedirectTargetPath)],
                            [],
                            _cts.Token).ConfigureAwait(false);
                        return;
                    }

                    // Validate Basic authentication if required.
                    if (_behavior.RequiredBasicCredentials is { } basicCreds)
                    {
                        string expectedBasic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{basicCreds.Username}:{basicCreds.Password}"));
                        if (!headers.TryGetValue("Authorization", out string? authVal) ||
                            !string.Equals(authVal.Trim(), expectedBasic, StringComparison.Ordinal))
                        {
                            await SendSimpleResponseAsync(
                                stream,
                                401,
                                "Unauthorized",
                                [("WWW-Authenticate", $"Basic realm=\"{_behavior.AuthRealm}\""), ("Content-Type", "text/plain")],
                                Encoding.UTF8.GetBytes("Authentication required"),
                                _cts.Token).ConfigureAwait(false);
                            return;
                        }
                    }

                    // Validate Digest (MD5, qop="auth") authentication if required.
                    if (_behavior.RequiredDigestCredentials is { } digestCreds)
                    {
                        const string nonce = "flowpull-nonce-1";
                        if (!ValidateDigestAuthorization(headers, method, path, digestCreds.Username, digestCreds.Password, _behavior.AuthRealm, nonce))
                        {
                            await SendSimpleResponseAsync(
                                stream,
                                401,
                                "Unauthorized",
                                [("WWW-Authenticate", $"Digest realm=\"{_behavior.AuthRealm}\", nonce=\"{nonce}\", qop=\"auth\", algorithm=MD5"), ("Content-Type", "text/plain")],
                                Encoding.UTF8.GetBytes("Digest authentication required"),
                                _cts.Token).ConfigureAwait(false);
                            return;
                        }
                    }

                    // Optional per-path response override (for simulating expired/refreshed signed URLs).
                    byte[] effectivePayload = _behavior.Payload;
                    string? overrideETag = null;
                    if (_behavior.PathResponseOverrides?.Invoke(path, reqIndex) is { } pathOverride)
                    {
                        if (pathOverride.StatusCode != 0 && pathOverride.StatusCode != 200 && pathOverride.StatusCode != 206)
                        {
                            await SendSimpleResponseAsync(
                                stream,
                                pathOverride.StatusCode,
                                pathOverride.StatusCode == 410 ? "Gone" : "Forbidden",
                                [("Content-Type", "text/plain")],
                                Encoding.UTF8.GetBytes($"Path returned HTTP {pathOverride.StatusCode}"),
                                _cts.Token).ConfigureAwait(false);
                            return;
                        }

                        if (pathOverride.PayloadOverride is not null)
                        {
                            effectivePayload = pathOverride.PayloadOverride;
                        }

                        overrideETag = pathOverride.ETag;
                    }

                    // Validate required headers (e.g. Cookie, Referer, User-Agent).
                    if (_behavior.RequiredHeaders is not null)
                    {
                        foreach (var (name, expectedValue) in _behavior.RequiredHeaders)
                        {
                            if (!headers.TryGetValue(name, out string? actualValue) ||
                                !actualValue.Contains(expectedValue, StringComparison.Ordinal))
                            {
                                await SendSimpleResponseAsync(
                                    stream,
                                    403,
                                    "Forbidden",
                                    [("Content-Type", "text/plain")],
                                    Encoding.UTF8.GetBytes($"Missing or invalid required header: {name}"),
                                    _cts.Token).ConfigureAwait(false);
                                return;
                            }
                        }
                    }

                    // Check concurrent throttling (429 / 503).
                    if (_behavior.MaxConcurrentBeforeThrottle.HasValue &&
                        currentActive > _behavior.MaxConcurrentBeforeThrottle.Value)
                    {
                        var extra = new List<(string, string)> { ("Content-Type", "text/plain") };
                        if (_behavior.RetryAfterSeconds.HasValue)
                        {
                            extra.Add(("Retry-After", _behavior.RetryAfterSeconds.Value.ToString()));
                        }

                        string reason = _behavior.ThrottleStatusCode == 503 ? "Service Unavailable" : "Too Many Requests";
                        await SendSimpleResponseAsync(
                            stream,
                            _behavior.ThrottleStatusCode,
                            reason,
                            extra,
                            Encoding.UTF8.GetBytes("Throttled"),
                            _cts.Token).ConfigureAwait(false);
                        return;
                    }

                    // Parse Range header.
                    bool hasRange = TryParseRangeHeader(headers, effectivePayload.Length, out long rangeStart, out long rangeEnd, out bool validRange);
                    if (hasRange && !validRange && _behavior.SupportsRange)
                    {
                        await SendSimpleResponseAsync(
                            stream,
                            416,
                            "Range Not Satisfiable",
                            [("Content-Range", $"bytes */{effectivePayload.Length}")],
                            [],
                            _cts.Token).ConfigureAwait(false);
                        return;
                    }

                    if (hasRange && validRange)
                    {
                        RangesRequested.Enqueue((rangeStart, rangeEnd));
                    }

                    // Inject bogus text payload at offset 0 disguised as 200/206.
                    long effectiveStart = hasRange && validRange ? rangeStart : 0;
                    if (_behavior.BogusOffsetZeroPayloadMaxCount.HasValue &&
                        effectiveStart == 0 &&
                        Volatile.Read(ref _bogusServedCount) < _behavior.BogusOffsetZeroPayloadMaxCount.Value)
                    {
                        Interlocked.Increment(ref _bogusServedCount);
                        byte[] bogusBytes = Encoding.UTF8.GetBytes(_behavior.BogusPayloadText);
                        var bogusHeaders = new List<(string, string)>
                        {
                            ("Content-Type", _behavior.BogusContentType)
                        };
                        if (_behavior.BogusStatusCode == 206 && _behavior.IncludeBogusContentRange)
                        {
                            bogusHeaders.Add(("Content-Range", $"bytes 0-{Math.Max(0, bogusBytes.Length - 1)}/{effectivePayload.Length}"));
                        }

                        string reason = _behavior.BogusStatusCode == 206 ? "Partial Content" : "OK";
                        await SendSimpleResponseAsync(stream, _behavior.BogusStatusCode, reason, bogusHeaders, bogusBytes, _cts.Token)
                            .ConfigureAwait(false);
                        return;
                    }

                    // Determine ETag and Content-Type for this request.
                    string? etag = overrideETag ?? _behavior.ETag;
                    if (overrideETag is null && _behavior.SwitchETagAfterRequestCount.HasValue && reqIndex > _behavior.SwitchETagAfterRequestCount.Value)
                    {
                        etag = _behavior.SwitchedETag;
                    }

                    string contentType = _behavior.ContentType;
                    if (_behavior.ReturnHtmlContentTypeOnRequests is not null &&
                        _behavior.ReturnHtmlContentTypeOnRequests.Contains(reqIndex))
                    {
                        contentType = "text/html; charset=utf-8";
                    }

                    bool isPartial = _behavior.SupportsRange && hasRange && validRange;
                    long start = isPartial ? rangeStart : 0;
                    long end = isPartial ? rangeEnd : effectivePayload.Length - 1;
                    long contentLength = effectivePayload.Length == 0 ? 0 : (end - start + 1);

                    var sb = new StringBuilder();
                    sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                    sb.Append($"Content-Type: {contentType}\r\n");
                    if (isPartial)
                    {
                        sb.Append($"Accept-Ranges: bytes\r\n");
                        sb.Append($"Content-Range: bytes {start}-{end}/{effectivePayload.Length}\r\n");
                        sb.Append($"Content-Length: {contentLength}\r\n");
                    }
                    else if (_behavior.SendContentLengthOn200)
                    {
                        sb.Append($"Content-Length: {contentLength}\r\n");
                    }

                    if (!string.IsNullOrEmpty(etag))
                    {
                        sb.Append($"ETag: {etag}\r\n");
                    }

                    if (_behavior.LastModified.HasValue)
                    {
                        sb.Append($"Last-Modified: {_behavior.LastModified.Value:R}\r\n");
                    }

                    if (!string.IsNullOrEmpty(_behavior.ContentDispositionFileName))
                    {
                        sb.Append($"Content-Disposition: attachment; filename=\"{_behavior.ContentDispositionFileName}\"\r\n");
                    }

                    sb.Append("Connection: close\r\n\r\n");
                    byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);

                    // Simulate stalled 0 B/s worker after headers are sent.
                    if (_behavior.StallRequestIndices is not null && _behavior.StallRequestIndices.Contains(reqIndex))
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(15), _cts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }

                        return;
                    }

                    // If we injected HTML content-type switch, send an HTML body to mimic proxy/login error page.
                    if (_behavior.ReturnHtmlContentTypeOnRequests is not null &&
                        _behavior.ReturnHtmlContentTypeOnRequests.Contains(reqIndex))
                    {
                        byte[] htmlErr = Encoding.UTF8.GetBytes("<html><head><title>Error</title></head><body>Blocked</body></html>");
                        await stream.WriteAsync(htmlErr, _cts.Token).ConfigureAwait(false);
                        await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                        return;
                    }

                    if (method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) || contentLength == 0)
                    {
                        return;
                    }

                    int? dropAfterBytes = _behavior.DropAfterBytesSelector?.Invoke(reqIndex, start);
                    long bytesSent = 0;
                    long remaining = contentLength;
                    int offset = (int)start;

                    while (remaining > 0 && !_cts.IsCancellationRequested)
                    {
                        int toSend = (int)Math.Min(remaining, Math.Max(1, _behavior.WriteChunkSize));
                        if (dropAfterBytes.HasValue && bytesSent + toSend > dropAfterBytes.Value)
                        {
                            toSend = Math.Max(0, dropAfterBytes.Value - (int)bytesSent);
                            if (toSend > 0)
                            {
                                await stream.WriteAsync(effectivePayload.AsMemory(offset, toSend), _cts.Token).ConfigureAwait(false);
                                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                            }

                            // Hard TCP abort without finishing Content-Length.
                            client.Client.LingerState = new LingerOption(true, 0);
                            return;
                        }

                        await stream.WriteAsync(effectivePayload.AsMemory(offset, toSend), _cts.Token).ConfigureAwait(false);
                        bytesSent += toSend;
                        offset += toSend;
                        remaining -= toSend;

                        if (_behavior.DelayBetweenChunksMs > 0 && remaining > 0)
                        {
                            await Task.Delay(_behavior.DelayBetweenChunksMs, _cts.Token).ConfigureAwait(false);
                        }
                    }

                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeRequests);
                }
            }
            catch
            {
                // Ignore client disconnects during fault simulation tests.
            }
        }
    }

    private void UpdateMaxConcurrency(int current)
    {
        while (true)
        {
            int observed = Volatile.Read(ref _maxObservedConcurrency);
            if (current <= observed)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _maxObservedConcurrency, current, observed) == observed)
            {
                return;
            }
        }
    }

    private static async Task<(string? Method, string? Path, Dictionary<string, string> Headers)> ReadHttpRequestAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var ms = new MemoryStream();
        byte[] buf = new byte[1];
        int matchState = 0;

        while (ms.Length < 16_384)
        {
            int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0)
            {
                return (null, null, headers);
            }

            byte b = buf[0];
            ms.WriteByte(b);
            matchState = matchState switch
            {
                0 => b == '\r' ? 1 : 0,
                1 => b == '\n' ? 2 : (b == '\r' ? 1 : 0),
                2 => b == '\r' ? 3 : 0,
                3 => b == '\n' ? 4 : (b == '\r' ? 1 : 0),
                _ => 0
            };

            if (matchState == 4)
            {
                break;
            }
        }

        string raw = Encoding.ASCII.GetString(ms.ToArray());
        string[] lines = raw.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return (null, null, headers);
        }

        string[] parts = lines[0].Split(' ');
        if (parts.Length < 2)
        {
            return (null, null, headers);
        }

        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                string key = lines[i][..colon].Trim();
                string val = lines[i][(colon + 1)..].Trim();
                headers[key] = val;
            }
        }

        return (parts[0], parts[1], headers);
    }

    private static bool TryParseRangeHeader(
        Dictionary<string, string> headers,
        int payloadLength,
        out long start,
        out long end,
        out bool valid)
    {
        start = 0;
        end = payloadLength - 1;
        valid = false;

        if (!headers.TryGetValue("Range", out string? rangeVal) || string.IsNullOrWhiteSpace(rangeVal))
        {
            return false;
        }

        if (!rangeVal.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string spec = rangeVal[6..].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return true;
        }

        string startStr = spec[..dash].Trim();
        string endStr = spec[(dash + 1)..].Trim();

        if (!long.TryParse(startStr, out start) || start < 0)
        {
            return true;
        }

        if (payloadLength == 0 || start >= payloadLength)
        {
            return true;
        }

        if (string.IsNullOrEmpty(endStr))
        {
            end = payloadLength - 1;
            valid = true;
            return true;
        }

        if (!long.TryParse(endStr, out end) || end < start)
        {
            return true;
        }

        end = Math.Min(end, payloadLength - 1);
        valid = true;
        return true;
    }

    private static bool ValidateDigestAuthorization(
        Dictionary<string, string> headers,
        string method,
        string path,
        string expectedUser,
        string expectedPass,
        string realm,
        string nonce)
    {
        if (!headers.TryGetValue("Authorization", out string? auth) ||
            !auth.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string token in auth[7..].Split(',', StringSplitOptions.TrimEntries))
        {
            int eq = token.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string key = token[..eq].Trim();
            string val = token[(eq + 1)..].Trim().Trim('"');
            parts[key] = val;
        }

        if (!parts.TryGetValue("username", out string? user) ||
            !string.Equals(user, expectedUser, StringComparison.Ordinal) ||
            !parts.TryGetValue("response", out string? clientResponse) ||
            !parts.TryGetValue("uri", out string? uri))
        {
            return false;
        }

        static string Md5Hex(string s) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(s)));
        string ha1 = Md5Hex($"{expectedUser}:{realm}:{expectedPass}");
        string ha2 = Md5Hex($"{method}:{uri}");
        string expectedResponse;
        if (parts.TryGetValue("qop", out string? qop) &&
            parts.TryGetValue("nc", out string? nc) &&
            parts.TryGetValue("cnonce", out string? cnonce))
        {
            expectedResponse = Md5Hex($"{ha1}:{nonce}:{nc}:{cnonce}:{qop}:{ha2}");
        }
        else
        {
            expectedResponse = Md5Hex($"{ha1}:{nonce}:{ha2}");
        }

        return string.Equals(clientResponse, expectedResponse, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task SendSimpleResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        IEnumerable<(string Name, string Value)> headers,
        byte[] body,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        foreach (var (name, value) in headers)
        {
            sb.Append($"{name}: {value}\r\n");
        }

        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await Task.WhenAll(_clientTasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }

        _cts.Dispose();
    }
}
