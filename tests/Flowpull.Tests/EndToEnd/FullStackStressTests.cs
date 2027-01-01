using System.Diagnostics;
using Flowpull.Core;
using Flowpull.Core.Ipc;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Engine;
using Flowpull.Engine.Models;
using Flowpull.NativeHost;
using Flowpull.TestServer;

namespace Flowpull.Tests.EndToEnd;

public sealed class FullStackStressTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public FullStackStressTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FlowpullStress_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "stress.db");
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

    [Fact]
    public async Task FullStack_NativeHostToIpcToDownloadManager_WithSocks5AuthStrictCookieDropsAnd429_MatchesSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(2 * 1024 * 1024, seed: 501);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        string pipeName = "Flowpull.FullStack." + Guid.NewGuid().ToString("N");

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            SupportsRange = true,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 4,
            RequiredHeaders = new Dictionary<string, string>
            {
                ["Cookie"] = "__Host-nc_sameSiteCookiestrict=true",
                ["Referer"] = "https://cloud.local/apps/files/",
                ["User-Agent"] = "FlowpullChromiumE2E/1.0"
            },
            DropAfterBytesSelector = (reqIdx, _) => reqIdx is 1 or 2 ? 64 * 1024 : null,
            MaxConcurrentBeforeThrottle = 2,
            ThrottleStatusCode = 429
        });

        await using var socksProxy = new LocalSocks5ProxyServer("fpuser", "fppass");
        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store, engineOverrides: new DownloadEngineOptions
        {
            MinSplitSizeBytes = 256 * 1024,
            InitialBackoff = TimeSpan.FromMilliseconds(40),
            MaxBackoff = TimeSpan.FromMilliseconds(200),
            AdaptiveEvaluationInterval = TimeSpan.FromMilliseconds(200)
        });

        await manager.InitializeAsync(startScheduler: false);
        await store.UpsertProxyRuleAsync(new ProxyRule(
            Guid.NewGuid(),
            "Local SOCKS5 Rule",
            "127.0.0.1",
            1,
            true,
            ProxyConfig.Socks5(socksProxy.Host, socksProxy.Port, "fpuser", "fppass"),
            DateTimeOffset.UtcNow));

        Guid? createdJobId = null;
        await using var ipcServer = new FlowpullIpcServer(async (req, ct) =>
        {
            if (req.Command == IpcCommands.AddDownload)
            {
                var p = IpcFraming.FromJsonElement<IpcAddDownloadPayload>(req.Payload);
                if (p is null)
                {
                    return new IpcResponse(false, "Missing payload");
                }

                var headers = p.Headers is not null
                    ? new Dictionary<string, string>(p.Headers, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(p.Referrer) && !headers.ContainsKey("Referer"))
                {
                    headers["Referer"] = p.Referrer;
                }

                var job = await manager.AddDownloadAsync(new AddDownloadOptions
                {
                    Url = new Uri(p.Url),
                    FileName = p.FileName,
                    Headers = headers,
                    StartImmediately = p.StartImmediately
                }, ct);
                createdJobId = job.Id;
                return new IpcResponse(true, Data: IpcFraming.ToJsonElement(new { id = job.Id }));
            }

            return new IpcResponse(false, "Unknown command");
        }, pipeName);
        ipcServer.Start();

        string hostExe = ResolveNativeHostExe();
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = $"--pipe {pipeName}",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        await NativeMessagingFraming.WriteMessageAsync(proc.StandardInput.BaseStream, new
        {
            command = "add_download",
            url = server.GetFileUri("/nextcloud-backup.tar.gz").AbsoluteUri,
            fileName = "nextcloud-backup.tar.gz",
            referrer = "https://cloud.local/apps/files/",
            headers = new Dictionary<string, string>
            {
                ["Cookie"] = "__Host-nc_sameSiteCookiestrict=true; sid=nextcloud99",
                ["User-Agent"] = "FlowpullChromiumE2E/1.0"
            },
            startImmediately = true
        });
        proc.StandardInput.Close();

        using var resp = await NativeMessagingFraming.ReadMessageAsync(proc.StandardOutput.BaseStream);
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, proc.ExitCode);
        Assert.NotNull(resp);
        Assert.True(resp!.RootElement.GetProperty("ok").GetBoolean());
        Assert.NotNull(createdJobId);

        var finished = await WaitForCompletionAsync(manager, createdJobId!.Value, TimeSpan.FromSeconds(25));
        Assert.Equal(DownloadStatus.Completed, finished.Status);
        Assert.True(socksProxy.ProxiedConnectionCount >= 1);
        Assert.Equal(0, socksProxy.RejectedAuthCount);
        Assert.Equal(0, server.HeadRequestCount);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(finished.DestinationPath));
    }

    [Fact]
    public async Task Stress_16MiB_HighConcurrencyWorkStealingWithDropsAndHtmlSwitch_MatchesSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(16 * 1024 * 1024, seed: 502);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            SupportsRange = true,
            WriteChunkSize = 32_768,
            DelayBetweenChunksMs = 1,
            DropAfterBytesSelector = (reqIdx, _) => reqIdx is 2 or 5 ? 96 * 1024 : null,
            ReturnHtmlContentTypeOnRequests = new HashSet<int> { 4 }
        });

        var engine = new DownloadEngine();
        string dest = Path.Combine(_tempDir, "stress-16mb.bin");
        var result = await engine.DownloadAsync(new DownloadRequest
        {
            Url = server.GetFileUri("/stress-16mb.bin"),
            DestinationPath = dest,
            InitialConnections = 4,
            MaxConnections = 12,
            MinSplitSizeBytes = 256 * 1024,
            InitialBackoff = TimeSpan.FromMilliseconds(35),
            MaxBackoff = TimeSpan.FromMilliseconds(200),
            AdaptiveEvaluationInterval = TimeSpan.FromMilliseconds(150)
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(0, server.HeadRequestCount);
        Assert.True(server.RangesRequested.Count >= 4, $"Expected >= 4 range requests, got {server.RangesRequested.Count}.");
        Assert.False(File.Exists(dest + ".flowpart"));
        Assert.Equal(payload.Length, new FileInfo(dest).Length);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(dest));
    }

    [Fact]
    public async Task Stress_FiveConcurrentDownloads_GlobalRateLimit_PauseAll_ResumeAll_AllMatchSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(512 * 1024, seed: 503);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 10
        });

        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store, engineOverrides: new DownloadEngineOptions
        {
            MinSplitSizeBytes = 256 * 1024
        });

        await manager.InitializeAsync(startScheduler: false);
        await manager.UpdateGlobalRateLimitAsync(256 * 1024);

        var q1 = new DownloadQueue(Guid.NewGuid(), "Queue A", 2);
        var q2 = new DownloadQueue(Guid.NewGuid(), "Queue B", 2);
        await store.UpsertQueueAsync(q1);
        await store.UpsertQueueAsync(q2);

        var ids = new List<Guid>();
        for (int i = 0; i < 5; i++)
        {
            var job = await manager.AddDownloadAsync(new AddDownloadOptions
            {
                Url = server.GetFileUri($"/multi-{i}.bin"),
                QueueId = i % 2 == 0 ? q1.Id : q2.Id,
                MaxConnections = 2,
                StartImmediately = true
            });
            ids.Add(job.Id);
        }

        // Wait until at least one job has written partial progress, then pause all.
        var progressDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < progressDeadline)
        {
            var jobs = await manager.GetAllJobsAsync();
            if (jobs.Any(j => j.DownloadedBytes >= 64 * 1024))
            {
                break;
            }

            await Task.Delay(40);
        }

        await manager.PauseAllAsync();

        var afterPause = await manager.GetAllJobsAsync();
        Assert.Contains(afterPause, j => j.Status == DownloadStatus.Paused && j.DownloadedBytes > 0);

        // Lift global limit and resume all to completion.
        await manager.UpdateGlobalRateLimitAsync(0);
        await manager.ResumeAllAsync();

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(25);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var jobs = await manager.GetAllJobsAsync();
            if (jobs.All(j => j.Status == DownloadStatus.Completed))
            {
                break;
            }

            if (jobs.Any(j => j.Status == DownloadStatus.Failed))
            {
                var failed = jobs.First(j => j.Status == DownloadStatus.Failed);
                Assert.Fail($"Job {failed.FileName} failed: {failed.ErrorCode} - {failed.ErrorMessage}");
            }

            await Task.Delay(50);
        }

        var completed = await manager.GetAllJobsAsync();
        Assert.Equal(5, completed.Count);
        Assert.All(completed, j =>
        {
            Assert.Equal(DownloadStatus.Completed, j.Status);
            Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(j.DestinationPath));
        });
    }

    private static async Task<DownloadJob> WaitForCompletionAsync(DownloadManager manager, Guid jobId, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var job = await manager.GetJobAsync(jobId);
            if (job is not null && job.Status is DownloadStatus.Completed or DownloadStatus.Failed)
            {
                return job;
            }

            await Task.Delay(50);
        }

        var last = await manager.GetJobAsync(jobId);
        throw new TimeoutException($"Timed out waiting for completion. Status: {last?.Status}, Error: {last?.ErrorMessage}");
    }

    private static string ResolveNativeHostExe()
    {
        string binaryName = OperatingSystem.IsWindows() ? "Flowpull.NativeHost.exe" : "Flowpull.NativeHost";
        string path = Path.Combine(AppContext.BaseDirectory, binaryName);
        if (File.Exists(path))
        {
            return path;
        }

        throw new FileNotFoundException($"{binaryName} not found in test output directory.", path);
    }
}
