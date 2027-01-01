using System.Text.Json;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Engine.Models;
using Microsoft.Data.Sqlite;

namespace Flowpull.Tests.Core;

public sealed class FlowpullDbStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public FlowpullDbStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FlowpullDbTests_" + Guid.NewGuid().ToString("N"));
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
    public async Task InitializeAsync_EnablesWalModeAndSeedsDefaults()
    {
        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await store.InitializeAsync();

        string journalMode = await store.GetJournalModeAsync();
        Assert.Equal("wal", journalMode);

        var queues = await store.GetAllQueuesAsync();
        Assert.True(queues.Count >= 2);
        Assert.Contains(queues, q => q.IsDefault);

        var categories = await store.GetAllCategoriesAsync();
        Assert.True(categories.Count >= 5);
        Assert.Contains(categories, c => c.Name == "Compressed");
    }

    [Fact]
    public async Task DownloadsAndSegments_CrudAndCascadeDelete_WorkProperly()
    {
        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await store.InitializeAsync();

        var queues = await store.GetAllQueuesAsync();
        var categories = await store.GetAllCategoriesAsync();
        var now = DateTimeOffset.UtcNow;
        var job = new DownloadJob(
            Id: Guid.NewGuid(),
            Url: new Uri("https://example.com/archive.zip"),
            FinalUrl: new Uri("https://cdn.example.com/archive.zip"),
            DestinationPath: Path.Combine(_tempDir, "archive.zip"),
            TempFilePath: Path.Combine(_tempDir, "archive.zip.flowpart"),
            FileName: "archive.zip",
            CategoryId: categories[0].Id,
            QueueId: queues[0].Id,
            Status: DownloadStatus.Downloading,
            TotalBytes: 2_000_000,
            DownloadedBytes: 500_000,
            SupportsRange: true,
            ETag: "\"abc\"",
            LastModified: null,
            ContentType: "application/zip",
            Headers: new Dictionary<string, string> { ["Cookie"] = "a=b" },
            Proxy: ProxyConfig.Socks5("127.0.0.1", 1080, "u", "p"),
            IsProxyOverridden: true,
            MaxConnections: 6,
            PerDownloadRateLimitBytesPerSecond: 100_000,
            ErrorCode: null,
            ErrorMessage: null,
            CreatedUtc: now,
            UpdatedUtc: now,
            CompletedUtc: null,
            SortOrder: 1);

        await store.InsertDownloadAsync(job);
        await store.SaveSegmentsAsync(job.Id,
        [
            new SegmentCheckpoint(0, 0, 500_000, 999_999, SegmentState.Active),
            new SegmentCheckpoint(1, 1_000_000, 1_000_000, 1_999_999, SegmentState.Pending)
        ]);

        var loaded = await store.GetDownloadAsync(job.Id);
        Assert.NotNull(loaded);
        Assert.Equal("archive.zip", loaded!.FileName);
        Assert.Equal("a=b", loaded.Headers["Cookie"]);
        Assert.Equal(ProxyMode.Socks5, loaded.Proxy.Mode);
        Assert.Equal("u", loaded.Proxy.Username);

        var segs = await store.GetSegmentsAsync(job.Id);
        Assert.Equal(2, segs.Count);
        Assert.Equal(500_000, segs[0].Position);

        // Cascade delete removes segments too.
        await store.DeleteDownloadAsync(job.Id);
        Assert.Null(await store.GetDownloadAsync(job.Id));
        Assert.Empty(await store.GetSegmentsAsync(job.Id));
    }

    [Fact]
    public async Task RecoverInterruptedDownloadsAsync_ResetsActiveJobsAndSegments()
    {
        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await store.InitializeAsync();

        var queues = await store.GetAllQueuesAsync();
        var categories = await store.GetAllCategoriesAsync();
        var now = DateTimeOffset.UtcNow;
        var job = new DownloadJob(
            Guid.NewGuid(), new Uri("https://example.com/a.bin"), null,
            Path.Combine(_tempDir, "a.bin"), Path.Combine(_tempDir, "a.bin.flowpart"), "a.bin",
            categories[0].Id, queues[0].Id, DownloadStatus.Downloading, 1000, 200, true,
            "\"e\"", null, "application/octet-stream", new Dictionary<string, string>(),
            ProxyConfig.Direct, false, 4, 0, null, null, now, now, null, 1);

        await store.InsertDownloadAsync(job);
        await store.SaveSegmentsAsync(job.Id, [new SegmentCheckpoint(0, 0, 200, 999, SegmentState.Active)]);

        var recovered = await store.RecoverInterruptedDownloadsAsync(requeueInterrupted: false);
        Assert.Contains(job.Id, recovered);

        var updatedJob = await store.GetDownloadAsync(job.Id);
        Assert.Equal(DownloadStatus.Paused, updatedJob!.Status);

        var segs = await store.GetSegmentsAsync(job.Id);
        Assert.Equal(SegmentState.Pending, segs[0].State);
    }

    [Fact]
    public async Task SettingsProxyRulesAndQueues_PersistAcrossReopen()
    {
        var ruleId = Guid.NewGuid();
        var customQueueId = Guid.NewGuid();

        await using (var store = new FlowpullDbStore(_dbPath, _tempDir))
        {
            await store.InitializeAsync();
            await store.SaveSettingsAsync(new AppSettings
            {
                DefaultDownloadDirectory = _tempDir,
                GlobalRateLimitBytesPerSecond = 512_000,
                ClipboardMonitorEnabled = false
            });
            await store.UpsertProxyRuleAsync(new ProxyRule(
                ruleId, "Work Rule", "*.corp.local", 10, true,
                ProxyConfig.Http("127.0.0.1", 8080), DateTimeOffset.UtcNow));
            await store.UpsertQueueAsync(new DownloadQueue(
                customQueueId, "Night Queue", 1, IsDefault: false,
                ScheduleEnabled: true,
                ScheduleStartTime: new TimeOnly(2, 0),
                ScheduleStopTime: new TimeOnly(7, 0)));
        }

        await using (var reopened = new FlowpullDbStore(_dbPath, _tempDir))
        {
            await reopened.InitializeAsync();
            var settings = await reopened.GetSettingsAsync();
            Assert.Equal(512_000, settings.GlobalRateLimitBytesPerSecond);
            Assert.False(settings.ClipboardMonitorEnabled);

            var rules = await reopened.GetAllProxyRulesAsync();
            Assert.Single(rules);
            Assert.Equal(ruleId, rules[0].Id);

            var q = await reopened.GetQueueAsync(customQueueId);
            Assert.NotNull(q);
            Assert.True(q!.ScheduleEnabled);
            Assert.Equal(new TimeOnly(2, 0), q.ScheduleStartTime);
        }
    }

    [Fact]
    public async Task ShowAddDialogOnBrowserCapture_DefaultsTrueForNewAndLegacySettingsAndRoundTrips()
    {
        Assert.True(new AppSettings().ShowAddDialogOnBrowserCapture);

        var legacyOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var legacy = JsonSerializer.Deserialize<AppSettings>(
            """{"defaultDownloadDirectory":"C:\\Downloads","clipboardMonitorEnabled":true}""",
            legacyOptions);
        Assert.NotNull(legacy);
        Assert.True(legacy!.ShowAddDialogOnBrowserCapture);

        await using (var store = new FlowpullDbStore(_dbPath, _tempDir))
        {
            await store.InitializeAsync();
            await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO settings (key, value) VALUES ('app_settings', $val)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                    """;
                cmd.Parameters.AddWithValue("$val", """{"defaultDownloadDirectory":"C:\\Downloads","showProgressDialogOnStart":true}""");
                await cmd.ExecuteNonQueryAsync();
            }

            var loadedLegacy = await store.GetSettingsAsync();
            Assert.True(loadedLegacy.ShowAddDialogOnBrowserCapture);

            await store.SaveSettingsAsync(loadedLegacy with { ShowAddDialogOnBrowserCapture = false });
        }

        await using (var reopened = new FlowpullDbStore(_dbPath, _tempDir))
        {
            await reopened.InitializeAsync();
            var reloaded = await reopened.GetSettingsAsync();
            Assert.False(reloaded.ShowAddDialogOnBrowserCapture);
        }
    }
}
