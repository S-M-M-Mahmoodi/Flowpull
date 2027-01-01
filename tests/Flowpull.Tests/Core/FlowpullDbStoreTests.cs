using System.Text.Json;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Core.Security;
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

    [Fact]
    public async Task MigrationFromV100_AddsColumnsProtectsPlaintextAndHandlesCorruptCipher()
    {
        var queueId = Guid.Parse("11111111-1111-1111-1111-111111111101");
        var catId = Guid.Parse("22222222-2222-2222-2222-222222222201");
        var legacyJobId = Guid.NewGuid();
        var corruptJobId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.ToString("O");

        const string legacyHeadersJson = """{"Cookie":"sid=secret123"}""";

        // Create a real legacy v1.0.0 schema (user_version = 0, no pause_reason, no is_manually_stopped, plaintext secrets).
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE queues (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, max_concurrent INTEGER NOT NULL, is_default INTEGER NOT NULL,
                    schedule_enabled INTEGER NOT NULL, schedule_start_time TEXT NULL, schedule_stop_time TEXT NULL,
                    schedule_days_mask INTEGER NOT NULL, stop_action INTEGER NOT NULL
                );
                INSERT INTO queues VALUES ('{queueId:D}', 'Main Queue', 3, 1, 0, NULL, NULL, 127, 0);

                CREATE TABLE categories (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, save_directory TEXT NULL, extensions_json TEXT NOT NULL, is_default INTEGER NOT NULL
                );
                INSERT INTO categories VALUES ('{catId:D}', 'General', NULL, '[]', 1);

                CREATE TABLE proxy_rules (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, pattern TEXT NOT NULL, priority INTEGER NOT NULL,
                    is_enabled INTEGER NOT NULL, proxy_mode INTEGER NOT NULL, proxy_host TEXT NULL,
                    proxy_port INTEGER NOT NULL, proxy_username TEXT NULL, proxy_password TEXT NULL, created_utc TEXT NOT NULL
                );
                INSERT INTO proxy_rules VALUES ('{Guid.NewGuid():D}', 'Rule1', '*.example.com', 1, 1, 2, '127.0.0.1', 8080, 'ru', 'legacy-rule-pass', '{now}');

                CREATE TABLE downloads (
                    id TEXT PRIMARY KEY, url TEXT NOT NULL, final_url TEXT NULL, destination_path TEXT NOT NULL,
                    temp_file_path TEXT NOT NULL, file_name TEXT NOT NULL, category_id TEXT NOT NULL, queue_id TEXT NOT NULL,
                    status INTEGER NOT NULL, total_bytes INTEGER NULL, downloaded_bytes INTEGER NOT NULL, supports_range INTEGER NOT NULL,
                    etag TEXT NULL, last_modified TEXT NULL, content_type TEXT NULL, headers_json TEXT NOT NULL,
                    proxy_mode INTEGER NOT NULL, proxy_host TEXT NULL, proxy_port INTEGER NOT NULL, proxy_username TEXT NULL,
                    proxy_password TEXT NULL, is_proxy_overridden INTEGER NOT NULL, max_connections INTEGER NOT NULL,
                    rate_limit_bps INTEGER NOT NULL, error_code TEXT NULL, error_message TEXT NULL,
                    created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, completed_utc TEXT NULL, sort_order INTEGER NOT NULL
                );
                INSERT INTO downloads VALUES (
                    '{legacyJobId:D}', 'https://example.com/a.zip', NULL, 'C:\\a.zip', 'C:\\a.zip.flowpart', 'a.zip',
                    '{catId:D}', '{queueId:D}', 3, 1000, 200, 1, NULL, NULL, NULL, '{legacyHeadersJson}',
                    3, '127.0.0.1', 1080, 'u1', 'legacy-proxy-pass', 1, 4, 0, NULL, NULL, '{now}', '{now}', NULL, 1
                );
                INSERT INTO downloads VALUES (
                    '{corruptJobId:D}', 'https://example.com/b.zip', NULL, 'C:\\b.zip', 'C:\\b.zip.flowpart', 'b.zip',
                    '{catId:D}', '{queueId:D}', 3, 1000, 0, 1, NULL, NULL, NULL, 'dpapi:v1:!!!not-valid-base64!!!',
                    3, '127.0.0.1', 1080, 'u2', 'dpapi:v1:!!!bad-pass!!!', 1, 4, 0, NULL, NULL, '{now}', '{now}', NULL, 2
                );

                CREATE TABLE download_segments (
                    download_id TEXT NOT NULL, segment_id INTEGER NOT NULL, start_offset INTEGER NOT NULL,
                    position_offset INTEGER NOT NULL, end_offset INTEGER NOT NULL, state INTEGER NOT NULL,
                    PRIMARY KEY (download_id, segment_id),
                    FOREIGN KEY (download_id) REFERENCES downloads(id) ON DELETE CASCADE
                );
                CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                PRAGMA user_version = 0;
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var protector = new FakePrefixSecretProtector();
        await using var store = new FlowpullDbStore(_dbPath, _tempDir, protector);
        await store.InitializeAsync();

        Assert.Equal(FlowpullDbStore.CurrentSchemaVersion, await store.GetSchemaVersionAsync());

        // Legacy plaintext rows were migrated and encrypted in SQLite while remaining readable through the store.
        var legacy = await store.GetDownloadAsync(legacyJobId);
        Assert.NotNull(legacy);
        Assert.Equal("secret123", legacy!.Headers["Cookie"].Split('=')[1]);
        Assert.Equal("legacy-proxy-pass", legacy.Proxy.Password);
        Assert.Equal(PauseReason.None, legacy.PauseReason);

        var rule = (await store.GetAllProxyRulesAsync()).Single();
        Assert.Equal("legacy-rule-pass", rule.Proxy.Password);

        // Verify raw database values actually carry the encrypted prefix.
        await using (var rawConn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await rawConn.OpenAsync();
            await using var rawCmd = rawConn.CreateCommand();
            rawCmd.CommandText = $"SELECT headers_json, proxy_password FROM downloads WHERE id = '{legacyJobId:D}';";
            await using var r = await rawCmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.StartsWith("mock:v1:", r.GetString(0), StringComparison.Ordinal);
            Assert.StartsWith("mock:v1:", r.GetString(1), StringComparison.Ordinal);
        }

        // Corrupt cipher must NEVER crash and safely decodes as empty/null.
        var corrupt = await store.GetDownloadAsync(corruptJobId);
        Assert.NotNull(corrupt);
        Assert.Empty(corrupt!.Headers);
        Assert.Null(corrupt.Proxy.Password);
    }

    [Fact]
    public async Task SecretProtector_DpapiRoundTripAndCorruptCipher_WorkSafely()
    {
        var protector = SecretProtectorFactory.CreateDefault();
        string encrypted = protector.Protect("super-secret-value");
        if (OperatingSystem.IsWindows())
        {
            Assert.StartsWith(DpapiSecretProtector.Prefix, encrypted, StringComparison.Ordinal);
            Assert.NotEqual("super-secret-value", encrypted);
        }

        Assert.Equal("super-secret-value", protector.Unprotect(encrypted));
        Assert.Equal("legacy-plaintext", protector.Unprotect("legacy-plaintext"));
        Assert.Null(protector.Unprotect("dpapi:v1:!!!corrupt-base64!!!"));
    }

    [Fact]
    public async Task DeleteQueueAndCategory_ReassignDownloadsToDefaultsWithoutOrphans()
    {
        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await store.InitializeAsync();

        var defaultQueue = (await store.GetAllQueuesAsync()).First(q => q.IsDefault);
        var defaultCategory = (await store.GetAllCategoriesAsync()).First(c => c.IsDefault);

        var customQueue = new DownloadQueue(Guid.NewGuid(), "Temp Queue", 2);
        var customCategory = new DownloadCategory(Guid.NewGuid(), "Temp Cat", null, [".xyz"]);
        await store.UpsertQueueAsync(customQueue);
        await store.UpsertCategoryAsync(customCategory);

        var now = DateTimeOffset.UtcNow;
        var job = new DownloadJob(
            Guid.NewGuid(), new Uri("https://example.com/test.xyz"), null,
            Path.Combine(_tempDir, "test.xyz"), Path.Combine(_tempDir, "test.xyz.flowpart"), "test.xyz",
            customCategory.Id, customQueue.Id, DownloadStatus.Queued, null, 0, false,
            null, null, null, new Dictionary<string, string>(), ProxyConfig.Direct, false, 4, 0,
            null, null, now, now, null, 1);
        await store.InsertDownloadAsync(job);

        await store.DeleteQueueAsync(customQueue.Id);
        await store.DeleteCategoryAsync(customCategory.Id);

        var reloaded = await store.GetDownloadAsync(job.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(defaultQueue.Id, reloaded!.QueueId);
        Assert.Equal(defaultCategory.Id, reloaded.CategoryId);
    }

    [Fact]
    public async Task SiteLogins_ProtectsPasswordsAndPersistsChecksumAndWarningColumns()
    {
        var protector = new FakePrefixSecretProtector();
        await using var store = new FlowpullDbStore(_dbPath, _tempDir, protector);
        await store.InitializeAsync();
        Assert.Equal(FlowpullDbStore.CurrentSchemaVersion, await store.GetSchemaVersionAsync());

        var login = new SiteLogin(Guid.NewGuid(), "Docs", "docs.example.com", "alice", "super-secret", true, DateTimeOffset.UtcNow);
        await store.UpsertSiteLoginAsync(login);

        var loaded = (await store.GetAllSiteLoginsAsync()).Single();
        Assert.Equal("alice", loaded.Username);
        Assert.Equal("super-secret", loaded.Password);

        // Verify password is encrypted at rest in SQLite.
        await using (var rawConn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await rawConn.OpenAsync();
            await using var cmd = rawConn.CreateCommand();
            cmd.CommandText = $"SELECT password FROM site_logins WHERE id = '{login.Id:D}';";
            string rawPass = (string)(await cmd.ExecuteScalarAsync())!;
            Assert.StartsWith("mock:v1:", rawPass);
            Assert.DoesNotContain("super-secret", rawPass);

            // Corrupt cipher must never crash reads.
            cmd.CommandText = $"UPDATE site_logins SET password = 'dpapi:v1:!!!corrupt!!!' WHERE id = '{login.Id:D}';";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var corruptLoaded = (await store.GetAllSiteLoginsAsync()).Single();
        Assert.Equal(string.Empty, corruptLoaded.Password);

        // Verify checksum & warning columns round-trip.
        var queue = (await store.GetAllQueuesAsync()).First();
        var cat = (await store.GetAllCategoriesAsync()).First();
        string expected = "sha256:" + new string('a', 64);
        var job = new DownloadJob(
            Guid.NewGuid(),
            new Uri("https://example.com/file.bin"),
            null,
            Path.Combine(_tempDir, "file.bin"),
            Path.Combine(_tempDir, "file.bin.flowpart"),
            "file.bin",
            cat.Id,
            queue.Id,
            DownloadStatus.Completed,
            100,
            100,
            true,
            null,
            null,
            "text/plain",
            new Dictionary<string, string>(),
            ProxyConfig.Direct,
            false,
            4,
            0,
            null,
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            1,
            PauseReason.None,
            false,
            expected,
            expected,
            ChecksumStatus.Verified,
            "Short plain-text warning");

        await store.InsertDownloadAsync(job);
        var loadedJob = await store.GetDownloadAsync(job.Id);
        Assert.NotNull(loadedJob);
        Assert.Equal(expected, loadedJob!.ExpectedChecksum);
        Assert.Equal(expected, loadedJob.ComputedChecksum);
        Assert.Equal(ChecksumStatus.Verified, loadedJob.ChecksumStatus);
        Assert.Equal("Short plain-text warning", loadedJob.WarningMessage);
    }

    private sealed class FakePrefixSecretProtector : ISecretProtector
    {
        private const string Prefix = "mock:v1:";

        public string Protect(string plaintext) =>
            string.IsNullOrEmpty(plaintext) || plaintext.StartsWith(Prefix, StringComparison.Ordinal)
                ? plaintext
                : Prefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext));

        public string? Unprotect(string storedValue)
        {
            if (string.IsNullOrEmpty(storedValue))
            {
                return string.Empty;
            }

            if (storedValue.StartsWith(DpapiSecretProtector.Prefix, StringComparison.Ordinal))
            {
                return null;
            }

            if (!storedValue.StartsWith(Prefix, StringComparison.Ordinal))
            {
                return storedValue;
            }

            try
            {
                return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(storedValue[Prefix.Length..]));
            }
            catch
            {
                return null;
            }
        }
    }
}
