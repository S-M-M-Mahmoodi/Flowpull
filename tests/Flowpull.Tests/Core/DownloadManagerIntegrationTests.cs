using Flowpull.Core;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Engine.Models;
using Flowpull.TestServer;

namespace Flowpull.Tests.Core;

public sealed class DownloadManagerIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public DownloadManagerIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FlowpullMgrTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "flowpull.db");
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
    public async Task AutoProxyRuleAndCategory_RouteThroughMatchedProxyAndMatchSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(256 * 1024, seed: 201);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior { Payload = payload });
        await using var proxy = new LocalHttpProxyServer();
        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store);

        await manager.InitializeAsync(startScheduler: false);
        await store.UpsertProxyRuleAsync(new ProxyRule(
            Guid.NewGuid(),
            "Local Proxy Rule",
            "127.0.0.1",
            1,
            true,
            ProxyConfig.Http(proxy.Host, proxy.Port),
            DateTimeOffset.UtcNow));

        var job = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/release.zip"),
            StartImmediately = true
        });

        var finished = await WaitForStatusAsync(manager, job.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Completed, finished.Status);
        Assert.True(proxy.ProxiedRequestCount >= 1);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(finished.DestinationPath));

        var categories = await store.GetAllCategoriesAsync();
        var compressed = categories.First(c => c.Name == "Compressed");
        Assert.Equal(compressed.Id, finished.CategoryId);
    }

    [Fact]
    public async Task QueueConcurrencyLimit_IsEnforcedAndAllJobsCompleteWithSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(256 * 1024, seed: 202);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 15
        });

        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store, engineOverrides: new DownloadEngineOptions
        {
            MinSplitSizeBytes = 512 * 1024
        });

        await manager.InitializeAsync(startScheduler: false);
        var queue = new DownloadQueue(Guid.NewGuid(), "Limited Queue", MaxConcurrentDownloads: 2);
        await store.UpsertQueueAsync(queue);

        var jobIds = new List<Guid>();
        for (int i = 0; i < 4; i++)
        {
            var job = await manager.AddDownloadAsync(new AddDownloadOptions
            {
                Url = server.GetFileUri($"/qfile{i}.bin"),
                QueueId = queue.Id,
                MaxConnections = 1,
                StartImmediately = true
            });
            jobIds.Add(job.Id);
        }

        // Sample active count briefly and verify <= 2 throughout.
        int maxObserved = 0;
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var jobs = await manager.GetAllJobsAsync();
            int active = jobs.Count(j => j.QueueId == queue.Id && j.Status is DownloadStatus.Probing or DownloadStatus.Downloading);
            maxObserved = Math.Max(maxObserved, active);
            if (jobs.All(j => j.Status == DownloadStatus.Completed))
            {
                break;
            }

            await Task.Delay(30);
        }

        Assert.True(maxObserved <= 2, $"Expected queue concurrency <= 2, observed {maxObserved}.");
        var allDone = await manager.GetAllJobsAsync();
        Assert.All(allDone, j =>
        {
            Assert.Equal(DownloadStatus.Completed, j.Status);
            Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(j.DestinationPath));
        });
    }

    [Fact]
    public async Task CrashAndRestartResume_RecoversAndCompletesWithExactSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(1024 * 1024, seed: 203);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 20
        });

        Guid jobId;
        string destPath;

        // First manager instance starts download and pauses mid-flight (persisting checkpoints to SQLite WAL).
        await using (var store1 = new FlowpullDbStore(_dbPath, _tempDir))
        await using (var manager1 = new DownloadManager(store1, engineOverrides: new DownloadEngineOptions
        {
            MinSplitSizeBytes = 256 * 1024
        }))
        {
            await manager1.InitializeAsync(startScheduler: false);
            var reachedPartial = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager1.ProgressUpdated += (_, snap) =>
            {
                if (snap.DownloadedBytes >= 200 * 1024)
                {
                    reachedPartial.TrySetResult(true);
                }
            };

            var job = await manager1.AddDownloadAsync(new AddDownloadOptions
            {
                Url = server.GetFileUri("/crash-test.bin"),
                MaxConnections = 2,
                StartImmediately = true
            });
            jobId = job.Id;
            destPath = job.DestinationPath;

            await reachedPartial.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await manager1.PauseAsync(jobId);

            // Simulate an unclean crash leaving the job marked Downloading and a segment Active in SQLite.
            var mid = await store1.GetDownloadAsync(jobId);
            Assert.NotNull(mid);
            Assert.True(mid!.DownloadedBytes > 0);
            Assert.True(File.Exists(mid.TempFilePath));

            await store1.UpdateDownloadAsync(mid with { Status = DownloadStatus.Downloading });
            var segs = await store1.GetSegmentsAsync(jobId);
            Assert.NotEmpty(segs);
            var crashedSegs = segs.Select((s, idx) => idx == 0 ? s with { State = SegmentState.Active } : s).ToList();
            await store1.SaveSegmentsAsync(jobId, crashedSegs);
        }

        // Fresh manager instance reopens the same SQLite WAL database, recovers, resumes, and matches SHA-256.
        await using (var store2 = new FlowpullDbStore(_dbPath, _tempDir))
        await using (var manager2 = new DownloadManager(store2, engineOverrides: new DownloadEngineOptions
        {
            MinSplitSizeBytes = 256 * 1024
        }))
        {
            await manager2.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);
            var recovered = await manager2.GetJobAsync(jobId);
            Assert.NotNull(recovered);
            Assert.Equal(DownloadStatus.Paused, recovered!.Status);

            var recoveredSegs = await manager2.GetSegmentsAsync(jobId);
            Assert.All(recoveredSegs, s => Assert.NotEqual(SegmentState.Active, s.State));

            await manager2.StartOrResumeAsync(jobId);
            var completed = await WaitForStatusAsync(manager2, jobId, DownloadStatus.Completed, TimeSpan.FromSeconds(20));
            Assert.Equal(DownloadStatus.Completed, completed.Status);
            Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(destPath));
        }
    }

    private static async Task<DownloadJob> WaitForStatusAsync(
        DownloadManager manager,
        Guid jobId,
        DownloadStatus expected,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var job = await manager.GetJobAsync(jobId);
            if (job is not null && (job.Status == expected || job.Status == DownloadStatus.Failed))
            {
                return job;
            }

            await Task.Delay(50);
        }

        var final = await manager.GetJobAsync(jobId);
        throw new TimeoutException($"Timed out waiting for status {expected}. Current: {final?.Status}, Error: {final?.ErrorMessage}");
    }
}
