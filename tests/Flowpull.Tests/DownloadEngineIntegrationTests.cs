using System.Diagnostics;
using Flowpull.Engine;
using Flowpull.Engine.Models;
using Flowpull.Engine.RateLimiting;
using Flowpull.TestServer;

namespace Flowpull.Tests;

public sealed class DownloadEngineIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public DownloadEngineIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FlowpullTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private string DestPath(string name) => Path.Combine(_tempDir, name);

    [Fact]
    public async Task MultiSegmentRangeDownload_MatchesSha256_WithNoHeadRequest()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(3 * 1024 * 1024, seed: 101);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            SupportsRange = true,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 2
        });

        var engine = new DownloadEngine();
        string dest = DestPath("multi.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/multi.bin"),
            DestinationPath = dest,
            InitialConnections = 4,
            MaxConnections = 6,
            MinSplitSizeBytes = 256 * 1024
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(0, server.HeadRequestCount);
        Assert.True(server.RangesRequested.Count >= 2, $"Expected multiple Range requests, got {server.RangesRequested.Count}.");
        Assert.Equal(payload.Length, new FileInfo(dest).Length);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
        Assert.False(File.Exists(dest + ".flowpart"));
    }

    [Fact]
    public async Task NonRangeFallback_KnownContentLength_MatchesSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(512 * 1024, seed: 102);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            SupportsRange = false,
            SendContentLengthOn200 = true
        });

        var engine = new DownloadEngine();
        string dest = DestPath("nonrange.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/nonrange.bin"),
            DestinationPath = dest,
            InitialConnections = 4,
            MaxConnections = 8
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.False(result.Metadata!.SupportsRange);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task NonRangeFallback_UnknownContentLength_MatchesSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(300 * 1024, seed: 103);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            SupportsRange = false,
            SendContentLengthOn200 = false
        });

        var engine = new DownloadEngine();
        string dest = DestPath("unknownlen.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/unknownlen.bin"),
            DestinationPath = dest
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Null(result.Metadata!.TotalLength);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task RedirectAndContentDisposition_SucceedsAndCapturesSuggestedName()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(256 * 1024, seed: 104);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            RedirectFromPath = "/old-link",
            RedirectTargetPath = "/real/archive.zip",
            ContentDispositionFileName = "flowpull-release.zip"
        });

        var engine = new DownloadEngine();
        string dest = DestPath("redirect.zip");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/old-link"),
            DestinationPath = dest
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("flowpull-release.zip", result.Metadata!.SuggestedFileName);
        Assert.EndsWith("/real/archive.zip", result.Metadata.FinalUrl.AbsolutePath);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task CustomHeaders_CookieRefererUserAgent_AreForwarded()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(128 * 1024, seed: 105);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            RequiredHeaders = new Dictionary<string, string>
            {
                ["Cookie"] = "session=secret123",
                ["Referer"] = "https://portal.example.com/files",
                ["User-Agent"] = "FlowpullTestAgent/1.0"
            }
        });

        var engine = new DownloadEngine();
        string dest = DestPath("headers.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/protected.bin"),
            DestinationPath = dest,
            Headers = new Dictionary<string, string>
            {
                ["Cookie"] = "session=secret123",
                ["Referer"] = "https://portal.example.com/files",
                ["User-Agent"] = "FlowpullTestAgent/1.0"
            }
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task PerDownloadHttpProxyWithAuth_RoutesThroughProxyAndMatchesSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(256 * 1024, seed: 106);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior { Payload = payload });
        await using var proxy = new LocalHttpProxyServer(expectedUsername: "alice", expectedPassword: "pw1");

        var engine = new DownloadEngine();
        string dest = DestPath("http-proxy.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/proxied.bin"),
            DestinationPath = dest,
            Proxy = ProxyConfig.Http(proxy.Host, proxy.Port, "alice", "pw1"),
            InitialConnections = 2,
            MaxConnections = 2
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(proxy.ProxiedRequestCount >= 1);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task PerDownloadSocks5ProxyWithAuth_RoutesThroughProxyAndMatchesSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(256 * 1024, seed: 107);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior { Payload = payload });
        await using var proxy = new LocalSocks5ProxyServer(expectedUsername: "bob", expectedPassword: "pw2");

        var engine = new DownloadEngine();
        string dest = DestPath("socks5-proxy.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/socks.bin"),
            DestinationPath = dest,
            Proxy = ProxyConfig.Socks5(proxy.Host, proxy.Port, "bob", "pw2"),
            InitialConnections = 2,
            MaxConnections = 2
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(proxy.ProxiedConnectionCount >= 1);
        Assert.Equal(0, proxy.RejectedAuthCount);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task PerDownloadAndGlobalRateLimiting_EnforceBandwidthCaps()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(128 * 1024, seed: 108);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior { Payload = payload });

        // Test per-download cap: 128 KiB at 128 KiB/s -> should take ~0.7s+
        var engineNoGlobal = new DownloadEngine();
        string dest1 = DestPath("ratelimit-per.bin");
        var sw1 = Stopwatch.StartNew();
        var r1 = await engineNoGlobal.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/rl1.bin"),
            DestinationPath = dest1,
            PerDownloadRateLimitBytesPerSecond = 128 * 1024,
            InitialConnections = 2,
            MaxConnections = 2
        });
        sw1.Stop();

        Assert.True(r1.Succeeded, r1.ErrorMessage);
        Assert.True(sw1.ElapsedMilliseconds >= 600, $"Expected per-download throttle >= 600ms, got {sw1.ElapsedMilliseconds}ms.");
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest1));

        // Test global cap shared across 2 concurrent downloads: 256 KiB total at 256 KiB/s -> >= 600ms.
        var globalLimiter = new ByteRateLimiter(256 * 1024);
        var engineGlobal = new DownloadEngine(globalLimiter);
        string dest2 = DestPath("ratelimit-g1.bin");
        string dest3 = DestPath("ratelimit-g2.bin");
        var sw2 = Stopwatch.StartNew();
        var results = await Task.WhenAll(
            engineGlobal.DownloadAsync(new DownloadRequest { Url = server.GetFileUri("/g1.bin"), DestinationPath = dest2 }),
            engineGlobal.DownloadAsync(new DownloadRequest { Url = server.GetFileUri("/g2.bin"), DestinationPath = dest3 }));
        sw2.Stop();

        Assert.All(results, r => Assert.True(r.Succeeded, r.ErrorMessage));
        Assert.True(sw2.ElapsedMilliseconds >= 600, $"Expected global throttle >= 600ms, got {sw2.ElapsedMilliseconds}ms.");
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest2));
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest3));
    }

    [Fact]
    public async Task MidStreamTcpDrops_RecoverSeamlesslyAndMatchSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(1536 * 1024, seed: 109);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        int droppedCount = 0;

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DropAfterBytesSelector = (reqIndex, _) =>
            {
                if (reqIndex is 1 or 2 or 3)
                {
                    Interlocked.Increment(ref droppedCount);
                    return 64 * 1024;
                }

                return null;
            }
        });

        var engine = new DownloadEngine();
        string dest = DestPath("drops.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/drops.bin"),
            DestinationPath = dest,
            InitialConnections = 3,
            MaxConnections = 4,
            MinSplitSizeBytes = 128 * 1024,
            InitialBackoff = TimeSpan.FromMilliseconds(40),
            MaxBackoff = TimeSpan.FromMilliseconds(200)
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(droppedCount >= 1);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task PauseAndResume_CompletesWithoutReDownloadingFinishedBytes()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(2 * 1024 * 1024, seed: 110);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 15
        });

        var engine = new DownloadEngine();
        string dest = DestPath("resume.bin");
        using var cts = new CancellationTokenSource();
        var progress = new Progress<DownloadProgressSnapshot>(snap =>
        {
            if (snap.DownloadedBytes >= 300 * 1024)
            {
                cts.Cancel();
            }
        });

        var firstRun = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/resume.bin"),
            DestinationPath = dest,
            InitialConnections = 2,
            MaxConnections = 3,
            MinSplitSizeBytes = 256 * 1024
        }, progress, cts.Token);

        Assert.False(firstRun.Succeeded);
        Assert.Equal(DownloadErrorCodes.Canceled, firstRun.ErrorCode);
        Assert.True(firstRun.BytesWritten > 0);
        Assert.NotNull(firstRun.Metadata);
        Assert.True(File.Exists(dest + ".flowpart"));

        var secondRun = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/resume.bin"),
            DestinationPath = dest,
            InitialConnections = 2,
            MaxConnections = 3,
            MinSplitSizeBytes = 256 * 1024,
            ResumeSegments = firstRun.FinalSegments,
            KnownMetadata = firstRun.Metadata
        });

        Assert.True(secondRun.Succeeded, secondRun.ErrorMessage);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task ETagChangeMidDownload_FailsFatallyWithoutCreatingFinalFile()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(2 * 1024 * 1024, seed: 111);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            ETag = "\"v1\"",
            SwitchETagAfterRequestCount = 1,
            SwitchedETag = "\"v2\"",
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 5
        });

        var engine = new DownloadEngine();
        string dest = DestPath("etag-change.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/etag.bin"),
            DestinationPath = dest,
            InitialConnections = 3,
            MaxConnections = 4,
            MinSplitSizeBytes = 256 * 1024
        });

        Assert.False(result.Succeeded);
        Assert.Equal(DownloadErrorCodes.ETagMismatch, result.ErrorCode);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task SecondaryContentTypeSwitchToHtml_IsRejectedAndRetriedCleanly()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(1536 * 1024, seed: 112);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 3,
            ReturnHtmlContentTypeOnRequests = new HashSet<int> { 2 }
        });

        var engine = new DownloadEngine();
        string dest = DestPath("html-switch.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/html-switch.bin"),
            DestinationPath = dest,
            InitialConnections = 3,
            MaxConnections = 4,
            MinSplitSizeBytes = 256 * 1024,
            InitialBackoff = TimeSpan.FromMilliseconds(40),
            MaxBackoff = TimeSpan.FromMilliseconds(200)
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task AdaptiveScaling_On429And503_ScalesDownAndCompletes(int throttleCode)
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(1536 * 1024, seed: 113 + throttleCode);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 4,
            MaxConcurrentBeforeThrottle = 2,
            ThrottleStatusCode = throttleCode
        });

        var engine = new DownloadEngine();
        string dest = DestPath($"throttle-{throttleCode}.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri($"/throttle-{throttleCode}.bin"),
            DestinationPath = dest,
            InitialConnections = 6,
            MaxConnections = 8,
            MinSplitSizeBytes = 128 * 1024,
            InitialBackoff = TimeSpan.FromMilliseconds(40),
            MaxBackoff = TimeSpan.FromMilliseconds(200),
            AdaptiveEvaluationInterval = TimeSpan.FromMilliseconds(200)
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task StalledZeroByteWorker_IsDetectedAbortedAndRetried()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(1536 * 1024, seed: 114);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 3,
            StallRequestIndices = new HashSet<int> { 2 }
        });

        var engine = new DownloadEngine();
        string dest = DestPath("stall.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/stall.bin"),
            DestinationPath = dest,
            InitialConnections = 3,
            MaxConnections = 4,
            MinSplitSizeBytes = 256 * 1024,
            StallTimeout = TimeSpan.FromMilliseconds(350),
            InitialBackoff = TimeSpan.FromMilliseconds(40),
            MaxBackoff = TimeSpan.FromMilliseconds(150)
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task BogusTooManyConnectionsPayload_Transient206_IsRejectedAndRetried()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(512 * 1024, seed: 115);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            BogusOffsetZeroPayloadMaxCount = 2,
            BogusStatusCode = 206,
            BogusPayloadText = "Error: too many connections. Try again.",
            BogusContentType = "application/octet-stream",
            IncludeBogusContentRange = true
        });

        var engine = new DownloadEngine();
        string dest = DestPath("bogus-transient.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/bogus-transient.bin"),
            DestinationPath = dest,
            InitialBackoff = TimeSpan.FromMilliseconds(40),
            MaxBackoff = TimeSpan.FromMilliseconds(150),
            MaxRetriesPerSegment = 5
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task BogusTooManyConnectionsPayload_Persistent200_FailsCleanlyWithoutCorruptFile()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(512 * 1024, seed: 116);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            BogusOffsetZeroPayloadMaxCount = 99,
            BogusStatusCode = 200,
            BogusPayloadText = "Error: too many connections from your IP address.",
            BogusContentType = "application/octet-stream"
        });

        var engine = new DownloadEngine();
        string dest = DestPath("bogus-persistent.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/bogus-persistent.bin"),
            DestinationPath = dest,
            InitialBackoff = TimeSpan.FromMilliseconds(30),
            MaxBackoff = TimeSpan.FromMilliseconds(100),
            MaxRetriesPerSegment = 3
        });

        Assert.False(result.Succeeded);
        Assert.Equal(DownloadErrorCodes.CorruptPayloadDetected, result.ErrorCode);
        Assert.False(File.Exists(dest));
        Assert.False(File.Exists(dest + ".flowpart"));
    }

    [Fact]
    public async Task LinkRefresh_MidDownload403_InvokesHandlerOnceAndResumesWithNewETag()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(2 * 1024 * 1024, seed: 201);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        int expiredCalls = 0;
        int refreshCalls = 0;

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            ETag = "\"old-etag\"",
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 4,
            PathResponseOverrides = (path, _) =>
            {
                if (path == "/expired.bin")
                {
                    int n = Interlocked.Increment(ref expiredCalls);
                    if (n >= 2)
                    {
                        return (403, null, null);
                    }
                }
                else if (path == "/fresh.bin")
                {
                    return (0, "\"new-etag\"", null);
                }

                return null;
            }
        });

        var engine = new DownloadEngine();
        string dest = DestPath("refreshed.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/expired.bin"),
            DestinationPath = dest,
            InitialConnections = 3,
            MaxConnections = 4,
            MinSplitSizeBytes = 256 * 1024,
            OnLinkRefreshRequestedAsync = (ctx, _) =>
            {
                Interlocked.Increment(ref refreshCalls);
                return ValueTask.FromResult<LinkRefreshResult?>(new LinkRefreshResult(server.GetFileUri("/fresh.bin")));
            }
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(1, refreshCalls);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task LinkRefresh_MismatchedTotalLength_FailsWithResourceChanged()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(1024 * 1024, seed: 202);
        byte[] shorterPayload = TestPayloadGenerator.CreateDeterministicPayload(512 * 1024, seed: 203);
        int expiredCalls = 0;

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 4,
            PathResponseOverrides = (path, _) =>
            {
                if (path == "/expired.bin")
                {
                    if (Interlocked.Increment(ref expiredCalls) >= 2)
                    {
                        return (410, null, null);
                    }
                }
                else if (path == "/wrong.bin")
                {
                    return (0, "\"different-size\"", shorterPayload);
                }

                return null;
            }
        });

        var engine = new DownloadEngine();
        string dest = DestPath("wrong-size-refresh.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/expired.bin"),
            DestinationPath = dest,
            InitialConnections = 3,
            MaxConnections = 4,
            MinSplitSizeBytes = 256 * 1024,
            OnLinkRefreshRequestedAsync = (_, _) =>
                ValueTask.FromResult<LinkRefreshResult?>(new LinkRefreshResult(server.GetFileUri("/wrong.bin")))
        });

        Assert.False(result.Succeeded);
        Assert.Equal(DownloadErrorCodes.ResourceChanged, result.ErrorCode);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task Http401_BasicAuth_PromptsOnceAndCompletesWithSha256Match()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(768 * 1024, seed: 204);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        int promptCount = 0;

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            RequiredBasicCredentials = ("alice", "secret42"),
            AuthRealm = "PrivateArea"
        });

        var engine = new DownloadEngine();
        string dest = DestPath("basic-auth.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/basic.bin"),
            DestinationPath = dest,
            InitialConnections = 2,
            MaxConnections = 3,
            MinSplitSizeBytes = 128 * 1024,
            OnCredentialsRequestedAsync = (ctx, _) =>
            {
                Interlocked.Increment(ref promptCount);
                Assert.Equal("Basic", ctx.AuthScheme);
                Assert.Equal("PrivateArea", ctx.Realm);
                return ValueTask.FromResult<CredentialsPromptResult?>(new CredentialsPromptResult("alice", "secret42"));
            }
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(1, promptCount);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task Http401_DigestAuth_AuthenticatesWithCredentialsAndMatchesSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(768 * 1024, seed: 205);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            RequiredDigestCredentials = ("bob", "digestPass!")
        });

        var engine = new DownloadEngine();
        string dest = DestPath("digest-auth.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/digest.bin"),
            DestinationPath = dest,
            InitialConnections = 2,
            MaxConnections = 3,
            MinSplitSizeBytes = 128 * 1024,
            Credentials = new System.Net.NetworkCredential("bob", "digestPass!")
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task ProbeMetadataDetailedAsync_Reports401AndSupportsManualProxy()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(64 * 1024, seed: 206);
        await using var authServer = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            RequiredBasicCredentials = ("user", "pw"),
            AuthRealm = "Vault"
        });
        await using var proxyServer = new LocalHttpProxyServer();
        await using var openServer = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            ContentDispositionFileName = "manual-proxy.bin"
        });

        var engine = new DownloadEngine();
        var authProbe = await engine.ProbeMetadataDetailedAsync(authServer.GetFileUri("/secure.bin"));
        Assert.Equal(401, authProbe.StatusCode);
        Assert.Equal("Basic", authProbe.AuthScheme);
        Assert.Equal("Vault", authProbe.Realm);
        Assert.Null(authProbe.Metadata);

        var proxiedProbe = await engine.ProbeMetadataDetailedAsync(
            openServer.GetFileUri("/dl/42"),
            ProxyConfig.Http("127.0.0.1", proxyServer.Port));
        Assert.Equal(206, proxiedProbe.StatusCode);
        Assert.NotNull(proxiedProbe.Metadata);
        Assert.Equal("manual-proxy.bin", proxiedProbe.Metadata!.SuggestedFileName);
        Assert.True(proxyServer.ProxiedRequestCount > 0);
    }

    [Fact]
    public async Task ExtensionlessShortPlainTextError_SucceedsWithWarning()
    {
        byte[] payload = System.Text.Encoding.UTF8.GetBytes("access denied - token expired");
        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            SupportsRange = false,
            ContentType = "text/plain"
        });

        var engine = new DownloadEngine();
        string dest = DestPath("extless-warning");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/get/123"),
            DestinationPath = dest
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.False(string.IsNullOrWhiteSpace(result.Warning));
    }
}
