using Flowpull.Core;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Engine;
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

    [Fact]
    public async Task AutoResumeOnStartup_RespectsInactiveScheduleWindowAndStartsWhenWindowOpens()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(128 * 1024, seed: 301);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        await using var server = new FaultyHttpTestServer(new TestServerBehavior { Payload = payload });

        var schedQueue = new DownloadQueue(
            Guid.NewGuid(), "Scheduled Night", 2, IsDefault: false,
            ScheduleEnabled: true,
            ScheduleStartTime: new TimeOnly(2, 0),
            ScheduleStopTime: new TimeOnly(7, 0));

        Guid jobId;
        await using (var store1 = new FlowpullDbStore(_dbPath, _tempDir))
        {
            await store1.InitializeAsync();
            await store1.UpsertQueueAsync(schedQueue);
            await store1.SaveSettingsAsync(new AppSettings
            {
                DefaultDownloadDirectory = _tempDir,
                AutoResumeInterruptedOnStartup = true
            });

            var cat = (await store1.GetAllCategoriesAsync()).First(c => c.IsDefault);
            var now = DateTimeOffset.UtcNow;
            var interruptedJob = new DownloadJob(
                Guid.NewGuid(), server.GetFileUri("/sched-auto.bin"), null,
                Path.Combine(_tempDir, "sched-auto.bin"), Path.Combine(_tempDir, "sched-auto.bin.flowpart"), "sched-auto.bin",
                cat.Id, schedQueue.Id, DownloadStatus.Downloading, null, 0, false,
                null, null, null, new Dictionary<string, string>(), ProxyConfig.Direct, false, 2, 0,
                null, null, now, now, null, 1);
            await store1.InsertDownloadAsync(interruptedJob);
            jobId = interruptedJob.Id;
        }

        // Restart OUTSIDE the 02:00-07:00 schedule window (at 12:00 UTC) with AutoResumeInterruptedOnStartup = true.
        var fakeClock = new MutableUtcTimeProvider(new DateTimeOffset(2027, 1, 4, 12, 0, 0, TimeSpan.Zero));
        await using var store2 = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager2 = new DownloadManager(store2, fakeClock);
        await manager2.InitializeAsync(autoResumeInterrupted: null, startScheduler: false);

        await Task.Delay(250);
        var outsideJob = await manager2.GetJobAsync(jobId);
        Assert.NotNull(outsideJob);
        Assert.Equal(DownloadStatus.Queued, outsideJob!.Status);

        // Move clock INSIDE schedule window and trigger scheduler evaluation -> now it runs and completes!
        fakeClock.SetUtcNow(new DateTimeOffset(2027, 1, 4, 3, 0, 0, TimeSpan.Zero));
        await manager2.Scheduler.EvaluateOnceAsync();
        await manager2.DispatchQueuesAsync();

        var completed = await WaitForStatusAsync(manager2, jobId, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(completed.DestinationPath));
    }

    [Fact]
    public async Task ScheduledStart_OnlyResumesSchedulePausedJobsAndNeverUserPaused()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(64 * 1024, seed: 302);
        await using var server = new FaultyHttpTestServer(new TestServerBehavior { Payload = payload });
        var clock = new MutableUtcTimeProvider(new DateTimeOffset(2027, 1, 4, 3, 0, 0, TimeSpan.Zero));

        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store, clock);
        await manager.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);

        var queue = new DownloadQueue(
            Guid.NewGuid(), "Night Only", 2, false,
            ScheduleEnabled: true,
            ScheduleStartTime: new TimeOnly(2, 0),
            ScheduleStopTime: new TimeOnly(7, 0));
        await store.UpsertQueueAsync(queue);

        var userPaused = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/user-paused.bin"),
            QueueId = queue.Id,
            StartImmediately = false
        });
        await store.UpdateDownloadAsync(userPaused with { PauseReason = PauseReason.User });

        var schedPaused = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/sched-paused.bin"),
            QueueId = queue.Id,
            StartImmediately = false
        });
        await store.UpdateDownloadAsync(schedPaused with { PauseReason = PauseReason.Schedule });

        await manager.StartQueueAsync(queue.Id, triggeredBySchedule: true);

        var doneSched = await WaitForStatusAsync(manager, schedPaused.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Completed, doneSched.Status);

        var stillUserPaused = await manager.GetJobAsync(userPaused.Id);
        Assert.Equal(DownloadStatus.Paused, stillUserPaused!.Status);
        Assert.Equal(PauseReason.User, stillUserPaused.PauseReason);
    }

    [Fact]
    public async Task ResumeAllAsync_SkipsFailedJobsAndManualStopPersistsAcrossRestart()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(64 * 1024, seed: 303);
        await using var server = new FaultyHttpTestServer(new TestServerBehavior { Payload = payload });

        Guid queueId;
        Guid pausedId;
        Guid failedId;

        await using (var store1 = new FlowpullDbStore(_dbPath, _tempDir))
        await using (var manager1 = new DownloadManager(store1))
        {
            await manager1.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);
            var customQueue = new DownloadQueue(Guid.NewGuid(), "Hold Queue", 2);
            await store1.UpsertQueueAsync(customQueue);
            queueId = customQueue.Id;

            var paused = await manager1.AddDownloadAsync(new AddDownloadOptions
            {
                Url = server.GetFileUri("/p.bin"),
                QueueId = queueId,
                StartImmediately = false
            });
            pausedId = paused.Id;

            var failed = await manager1.AddDownloadAsync(new AddDownloadOptions
            {
                Url = server.GetFileUri("/f.bin"),
                QueueId = queueId,
                StartImmediately = false
            });
            failedId = failed.Id;
            await store1.UpdateDownloadAsync(failed with { Status = DownloadStatus.Failed, ErrorCode = DownloadErrorCodes.HttpError });

            await manager1.StopQueueAsync(queueId, triggeredBySchedule: false);
        }

        // After restart, queue remains manually stopped.
        await using (var store2 = new FlowpullDbStore(_dbPath, _tempDir))
        await using (var manager2 = new DownloadManager(store2))
        {
            await manager2.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);
            var q = await store2.GetQueueAsync(queueId);
            Assert.True(q!.IsManuallyStopped);

            await manager2.ResumeAllAsync();
            var donePaused = await WaitForStatusAsync(manager2, pausedId, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
            Assert.Equal(DownloadStatus.Completed, donePaused.Status);

            var stillFailed = await manager2.GetJobAsync(failedId);
            Assert.Equal(DownloadStatus.Failed, stillFailed!.Status);
        }
    }

    [Fact]
    public async Task ContentDisposition_AutoRenamesExtensionlessUrlAndClassifiesFilesystemErrors()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(128 * 1024, seed: 304);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            ContentType = "application/pdf",
            ContentDispositionFileName = "report.pdf"
        });

        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store);
        await manager.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);

        var probed = await manager.Engine.ProbeMetadataAsync(server.GetFileUri("/get/42"));
        Assert.NotNull(probed);
        Assert.Equal("report.pdf", probed!.SuggestedFileName);
        Assert.Equal(payload.Length, probed.TotalLength);
        Assert.True(probed.SupportsRange);

        var job = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/get/42"),
            StartImmediately = true
        });
        var completed = await WaitForStatusAsync(manager, job.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal("report.pdf", completed.FileName);
        Assert.EndsWith("report.pdf", completed.DestinationPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(completed.DestinationPath));

        // Verify error classification
        Assert.Equal(DownloadErrorCodes.AccessDenied, DownloadEngine.ClassifyExceptionErrorCode(new UnauthorizedAccessException()));
        Assert.Equal(DownloadErrorCodes.InvalidPath, DownloadEngine.ClassifyExceptionErrorCode(new PathTooLongException()));
        var diskFullEx = new IOException("There is not enough space on the disk.") { HResult = unchecked((int)0x80070070) };
        Assert.Equal(DownloadErrorCodes.DiskFull, DownloadEngine.ClassifyExceptionErrorCode(diskFullEx));
    }

    [Fact]
    public async Task CleanExitInterruptedJob_AutoResumesOnRestart_WhileUserPausedStaysPaused()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(512 * 1024, seed: 305);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 20
        });

        Guid activeId;
        Guid userPausedId;

        await using (var store1 = new FlowpullDbStore(_dbPath, _tempDir))
        await using (var manager1 = new DownloadManager(store1, engineOverrides: new DownloadEngineOptions { MinSplitSizeBytes = 256 * 1024 }))
        {
            await manager1.InitializeAsync(autoResumeInterrupted: true, startScheduler: false);

            var userPaused = await manager1.AddDownloadAsync(new AddDownloadOptions
            {
                Url = server.GetFileUri("/manual-pause.bin"),
                StartImmediately = false
            });
            userPausedId = userPaused.Id;
            await store1.UpdateDownloadAsync(userPaused with { PauseReason = PauseReason.User });

            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager1.ProgressUpdated += (_, snap) =>
            {
                if (snap.DownloadedBytes >= 32 * 1024)
                {
                    started.TrySetResult(true);
                }
            };

            var active = await manager1.AddDownloadAsync(new AddDownloadOptions
            {
                Url = server.GetFileUri("/clean-exit.bin"),
                MaxConnections = 1,
                StartImmediately = true
            });
            activeId = active.Id;

            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Disposing manager1 performs a clean shutdown, marking the in-flight job Paused + PauseReason.Interrupted.
        }

        await using (var store2 = new FlowpullDbStore(_dbPath, _tempDir))
        {
            await store2.InitializeAsync();
            var afterCleanExit = await store2.GetDownloadAsync(activeId);
            Assert.NotNull(afterCleanExit);
            Assert.Equal(DownloadStatus.Paused, afterCleanExit!.Status);
            Assert.Equal(PauseReason.Interrupted, afterCleanExit.PauseReason);
        }

        // Reopen with AutoResumeInterruptedOnStartup = true (default).
        await using (var store3 = new FlowpullDbStore(_dbPath, _tempDir))
        await using (var manager3 = new DownloadManager(store3, engineOverrides: new DownloadEngineOptions { MinSplitSizeBytes = 256 * 1024 }))
        {
            await manager3.InitializeAsync(autoResumeInterrupted: null, startScheduler: false);

            var completed = await WaitForStatusAsync(manager3, activeId, DownloadStatus.Completed, TimeSpan.FromSeconds(20));
            Assert.Equal(DownloadStatus.Completed, completed.Status);
            Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(completed.DestinationPath));

            var stillPaused = await manager3.GetJobAsync(userPausedId);
            Assert.Equal(DownloadStatus.Paused, stillPaused!.Status);
            Assert.Equal(PauseReason.User, stillPaused.PauseReason);
        }
    }

    [Fact]
    public async Task ContentDisposition_DoesNotOverwriteUserSpecifiedExtensionlessFileName()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(64 * 1024, seed: 306);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            ContentType = "application/pdf",
            ContentDispositionFileName = "report.pdf"
        });

        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store);
        await manager.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);

        var job = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/get/42"),
            FileName = "myfile",
            StartImmediately = true
        });
        Assert.True(job.FileNameUserSpecified);

        var completed = await WaitForStatusAsync(manager, job.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal("myfile", completed.FileName);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(completed.DestinationPath));
    }

    [Fact]
    public async Task ExpectedChecksum_AutoVerifiesSha256AndFlagsMismatchWithoutDeletingFile()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(128 * 1024, seed: 307);
        string expectedSha = TestPayloadGenerator.ComputeSha256Hex(payload);
        string wrongSha = new string('f', 64);

        await using var server = new FaultyHttpTestServer(new TestServerBehavior { Payload = payload });
        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store);
        await manager.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);

        var okJob = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/ok.bin"),
            ExpectedChecksum = expectedSha,
            StartImmediately = true
        });
        var okCompleted = await WaitForChecksumStatusAsync(manager, okJob.Id, ChecksumStatus.Verified, TimeSpan.FromSeconds(15));
        Assert.Equal($"sha256:{expectedSha.ToLowerInvariant()}", okCompleted.ComputedChecksum);

        var badJob = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/bad.bin"),
            ExpectedChecksum = wrongSha,
            StartImmediately = true
        });
        var badCompleted = await WaitForChecksumStatusAsync(manager, badJob.Id, ChecksumStatus.Mismatch, TimeSpan.FromSeconds(15));
        Assert.True(File.Exists(badCompleted.DestinationPath));
    }

    [Fact]
    public async Task RefreshDownloadLinkAsync_ResumesFromPartFileAndMatchesSha256()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(1024 * 1024, seed: 308);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        int expiredHits = 0;

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            ETag = "\"v1\"",
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 4,
            PathResponseOverrides = (path, _) =>
            {
                if (path == "/old-signed.bin" && Interlocked.Increment(ref expiredHits) >= 2)
                {
                    return (403, null, null);
                }

                if (path == "/new-signed.bin")
                {
                    return (0, "\"v2\"", null);
                }

                return null;
            }
        });

        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store, engineOverrides: new DownloadEngineOptions { MinSplitSizeBytes = 256 * 1024 });
        await manager.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);

        var job = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/old-signed.bin"),
            MaxConnections = 3,
            StartImmediately = true
        });

        var failed = await WaitForStatusAsync(manager, job.Id, DownloadStatus.Failed, TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadErrorCodes.LinkExpired, failed.ErrorCode);

        await manager.RefreshDownloadLinkAsync(job.Id, server.GetFileUri("/new-signed.bin"), autoResume: true);
        var completed = await WaitForStatusAsync(manager, job.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal(server.GetFileUri("/new-signed.bin"), completed.Url);
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(completed.DestinationPath));
    }

    [Fact]
    public async Task SiteCredentialsHandler_SaveForSite_PersistsAndReusesLoginWithoutPromptingAgain()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(128 * 1024, seed: 309);
        string expectedHash = TestPayloadGenerator.ComputeSha256Hex(payload);
        int promptCount = 0;

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            RequiredBasicCredentials = ("demo", "pass99")
        });

        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store);
        manager.SiteCredentialsHandler = (_, _) =>
        {
            Interlocked.Increment(ref promptCount);
            return ValueTask.FromResult<CredentialsPromptResult?>(new CredentialsPromptResult("demo", "pass99", SaveForSite: true));
        };
        await manager.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);

        var job1 = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/file1.bin"),
            StartImmediately = true
        });
        var done1 = await WaitForStatusAsync(manager, job1.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(done1.DestinationPath));
        Assert.Equal(1, promptCount);

        var job2 = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/file2.bin"),
            StartImmediately = true
        });
        var done2 = await WaitForStatusAsync(manager, job2.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal(expectedHash, TestPayloadGenerator.ComputeSha256Hex(done2.DestinationPath));
        Assert.Equal(1, promptCount);
    }

    [Fact]
    public async Task LinkRefreshHandler_PersistsRefreshedUrlMd5VerifyAndWarningMessage()
    {
        byte[] payload = TestPayloadGenerator.CreateDeterministicPayload(1024 * 1024, seed: 310);
        string expectedSha = TestPayloadGenerator.ComputeSha256Hex(payload);
        string expectedMd5 = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(payload));
        int expiredHits = 0;

        await using var server = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = payload,
            ETag = "\"v1\"",
            WriteChunkSize = 16_384,
            DelayBetweenChunksMs = 4,
            PathResponseOverrides = (path, _) =>
            {
                if (path == "/auto-old.bin" && Interlocked.Increment(ref expiredHits) >= 2)
                {
                    return (410, null, null);
                }

                if (path == "/auto-new.bin")
                {
                    return (0, "\"v2\"", null);
                }

                return null;
            }
        });

        await using var warnServer = new FaultyHttpTestServer(new TestServerBehavior
        {
            Payload = System.Text.Encoding.UTF8.GetBytes("access denied: temporary block"),
            SupportsRange = false,
            ContentType = "text/plain"
        });

        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await using var manager = new DownloadManager(store, engineOverrides: new DownloadEngineOptions { MinSplitSizeBytes = 256 * 1024 });
        int refreshCount = 0;
        manager.LinkRefreshHandler = (_, _) =>
        {
            Interlocked.Increment(ref refreshCount);
            return ValueTask.FromResult<LinkRefreshResult?>(new LinkRefreshResult(server.GetFileUri("/auto-new.bin")));
        };
        await manager.InitializeAsync(autoResumeInterrupted: false, startScheduler: false);

        // 1. Automatic LinkRefreshHandler persists refreshed URL in SQLite and matches SHA-256.
        var job = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = server.GetFileUri("/auto-old.bin"),
            MaxConnections = 3,
            StartImmediately = true
        });
        var completed = await WaitForStatusAsync(manager, job.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.Equal(1, refreshCount);
        Assert.Equal(server.GetFileUri("/auto-new.bin"), completed.Url);
        Assert.Equal(expectedSha, TestPayloadGenerator.ComputeSha256Hex(completed.DestinationPath));

        // 2. Manual MD5 verification on completed download returns Verified.
        var md5Check = await manager.VerifyDownloadChecksumAsync(job.Id, $"md5:{expectedMd5}");
        Assert.Equal(ChecksumStatus.Verified, md5Check.Status);
        Assert.Equal($"md5:{expectedMd5}", md5Check.ComputedChecksum);

        // 3. Clearing expected checksum resets ComputedChecksum and ChecksumStatus.
        await manager.UpdateExpectedChecksumAsync(job.Id, null);
        var cleared = await manager.GetJobAsync(job.Id);
        Assert.Null(cleared!.ExpectedChecksum);
        Assert.Null(cleared.ComputedChecksum);
        Assert.Equal(ChecksumStatus.None, cleared.ChecksumStatus);

        // 4. Extensionless short text/plain error payload completes with persisted WarningMessage.
        var warnJob = await manager.AddDownloadAsync(new AddDownloadOptions
        {
            Url = warnServer.GetFileUri("/download/99"),
            StartImmediately = true
        });
        var warnDone = await WaitForStatusAsync(manager, warnJob.Id, DownloadStatus.Completed, TimeSpan.FromSeconds(15));
        Assert.False(string.IsNullOrWhiteSpace(warnDone.WarningMessage));
    }

    private static async Task<DownloadJob> WaitForChecksumStatusAsync(
        DownloadManager manager,
        Guid jobId,
        ChecksumStatus expected,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var job = await manager.GetJobAsync(jobId);
            if (job is not null && job.ChecksumStatus == expected)
            {
                return job;
            }

            await Task.Delay(50);
        }

        var last = await manager.GetJobAsync(jobId);
        throw new TimeoutException($"Timed out waiting for checksum status {expected}. Last: {last?.ChecksumStatus}");
    }

    private sealed class MutableUtcTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void SetUtcNow(DateTimeOffset value) => _now = value;
    }
}
