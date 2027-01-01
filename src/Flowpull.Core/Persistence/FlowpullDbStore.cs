using System.Text.Json;
using Flowpull.Core.Models;
using Flowpull.Core.Security;
using Flowpull.Engine.Models;
using Microsoft.Data.Sqlite;

namespace Flowpull.Core.Persistence;

/// <summary>
/// Crash-safe SQLite WAL persistence layer for jobs, exact segment checkpoints,
/// queues, categories, proxy rules, and settings.
/// </summary>
public sealed class FlowpullDbStore : IAsyncDisposable
{
    public const int CurrentSchemaVersion = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _databasePath;
    private readonly string _defaultDownloadDirectory;
    private readonly string _connectionString;
    private readonly ISecretProtector _secretProtector;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public FlowpullDbStore(
        string databasePath,
        string? defaultDownloadDirectory = null,
        ISecretProtector? secretProtector = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _defaultDownloadDirectory = string.IsNullOrWhiteSpace(defaultDownloadDirectory)
            ? AppSettings.GetSystemDownloadsPath()
            : Path.GetFullPath(defaultDownloadDirectory);
        _secretProtector = secretProtector ?? SecretProtectorFactory.CreateDefault();

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        string? dir = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(conn, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);

            const string schemaSql = """
                CREATE TABLE IF NOT EXISTS queues (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    max_concurrent INTEGER NOT NULL,
                    is_default INTEGER NOT NULL,
                    schedule_enabled INTEGER NOT NULL,
                    schedule_start_time TEXT NULL,
                    schedule_stop_time TEXT NULL,
                    schedule_days_mask INTEGER NOT NULL,
                    stop_action INTEGER NOT NULL,
                    is_manually_stopped INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS categories (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    save_directory TEXT NULL,
                    extensions_json TEXT NOT NULL,
                    is_default INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS proxy_rules (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    pattern TEXT NOT NULL,
                    priority INTEGER NOT NULL,
                    is_enabled INTEGER NOT NULL,
                    proxy_mode INTEGER NOT NULL,
                    proxy_host TEXT NULL,
                    proxy_port INTEGER NOT NULL,
                    proxy_username TEXT NULL,
                    proxy_password TEXT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS site_logins (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    host_pattern TEXT NOT NULL,
                    username TEXT NOT NULL,
                    password TEXT NOT NULL,
                    is_enabled INTEGER NOT NULL,
                    created_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS downloads (
                    id TEXT PRIMARY KEY,
                    url TEXT NOT NULL,
                    final_url TEXT NULL,
                    destination_path TEXT NOT NULL,
                    temp_file_path TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    category_id TEXT NOT NULL,
                    queue_id TEXT NOT NULL,
                    status INTEGER NOT NULL,
                    total_bytes INTEGER NULL,
                    downloaded_bytes INTEGER NOT NULL,
                    supports_range INTEGER NOT NULL,
                    etag TEXT NULL,
                    last_modified TEXT NULL,
                    content_type TEXT NULL,
                    headers_json TEXT NOT NULL,
                    proxy_mode INTEGER NOT NULL,
                    proxy_host TEXT NULL,
                    proxy_port INTEGER NOT NULL,
                    proxy_username TEXT NULL,
                    proxy_password TEXT NULL,
                    is_proxy_overridden INTEGER NOT NULL,
                    max_connections INTEGER NOT NULL,
                    rate_limit_bps INTEGER NOT NULL,
                    error_code TEXT NULL,
                    error_message TEXT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    completed_utc TEXT NULL,
                    sort_order INTEGER NOT NULL,
                    pause_reason INTEGER NOT NULL DEFAULT 0,
                    file_name_user_specified INTEGER NOT NULL DEFAULT 0,
                    expected_checksum TEXT NULL,
                    computed_checksum TEXT NULL,
                    checksum_status INTEGER NOT NULL DEFAULT 0,
                    warning_message TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_downloads_queue_status
                    ON downloads(queue_id, status, sort_order);

                CREATE TABLE IF NOT EXISTS download_segments (
                    download_id TEXT NOT NULL,
                    segment_id INTEGER NOT NULL,
                    start_offset INTEGER NOT NULL,
                    position_offset INTEGER NOT NULL,
                    end_offset INTEGER NOT NULL,
                    state INTEGER NOT NULL,
                    PRIMARY KEY (download_id, segment_id),
                    FOREIGN KEY (download_id) REFERENCES downloads(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;

            await ExecuteNonQueryAsync(conn, schemaSql, cancellationToken).ConfigureAwait(false);
            await RunMigrationsAsync(conn, cancellationToken).ConfigureAwait(false);
            await SeedDefaultsIfEmptyAsync(conn, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<string> GetJournalModeAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result?.ToString()?.ToLowerInvariant() ?? string.Empty;
    }

    public async Task<int> GetSchemaVersionAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result ?? 0);
    }

    // ==================== Downloads ====================

    public async Task InsertDownloadAsync(DownloadJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO downloads (
                    id, url, final_url, destination_path, temp_file_path, file_name,
                    category_id, queue_id, status, total_bytes, downloaded_bytes, supports_range,
                    etag, last_modified, content_type, headers_json,
                    proxy_mode, proxy_host, proxy_port, proxy_username, proxy_password, is_proxy_overridden,
                    max_connections, rate_limit_bps, error_code, error_message,
                    created_utc, updated_utc, completed_utc, sort_order, pause_reason, file_name_user_specified,
                    expected_checksum, computed_checksum, checksum_status, warning_message
                ) VALUES (
                    $id, $url, $final_url, $destination_path, $temp_file_path, $file_name,
                    $category_id, $queue_id, $status, $total_bytes, $downloaded_bytes, $supports_range,
                    $etag, $last_modified, $content_type, $headers_json,
                    $proxy_mode, $proxy_host, $proxy_port, $proxy_username, $proxy_password, $is_proxy_overridden,
                    $max_connections, $rate_limit_bps, $error_code, $error_message,
                    $created_utc, $updated_utc, $completed_utc, $sort_order, $pause_reason, $file_name_user_specified,
                    $expected_checksum, $computed_checksum, $checksum_status, $warning_message
                );
                """;
            BindDownloadParameters(cmd, job);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpdateDownloadAsync(DownloadJob job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE downloads SET
                    url = $url,
                    final_url = $final_url,
                    destination_path = $destination_path,
                    temp_file_path = $temp_file_path,
                    file_name = $file_name,
                    category_id = $category_id,
                    queue_id = $queue_id,
                    status = $status,
                    total_bytes = $total_bytes,
                    downloaded_bytes = $downloaded_bytes,
                    supports_range = $supports_range,
                    etag = $etag,
                    last_modified = $last_modified,
                    content_type = $content_type,
                    headers_json = $headers_json,
                    proxy_mode = $proxy_mode,
                    proxy_host = $proxy_host,
                    proxy_port = $proxy_port,
                    proxy_username = $proxy_username,
                    proxy_password = $proxy_password,
                    is_proxy_overridden = $is_proxy_overridden,
                    max_connections = $max_connections,
                    rate_limit_bps = $rate_limit_bps,
                    error_code = $error_code,
                    error_message = $error_message,
                    created_utc = $created_utc,
                    updated_utc = $updated_utc,
                    completed_utc = $completed_utc,
                    sort_order = $sort_order,
                    pause_reason = $pause_reason,
                    file_name_user_specified = $file_name_user_specified,
                    expected_checksum = $expected_checksum,
                    computed_checksum = $computed_checksum,
                    checksum_status = $checksum_status,
                    warning_message = $warning_message
                WHERE id = $id;
                """;
            BindDownloadParameters(cmd, job);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpdateDownloadProgressAsync(
        Guid downloadId,
        long downloadedBytes,
        long? totalBytes,
        DownloadStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            if (status.HasValue)
            {
                cmd.CommandText = """
                    UPDATE downloads
                    SET downloaded_bytes = $downloaded, total_bytes = COALESCE($total, total_bytes), status = $status, updated_utc = $updated
                    WHERE id = $id;
                    """;
                cmd.Parameters.AddWithValue("$status", (int)status.Value);
            }
            else
            {
                cmd.CommandText = """
                    UPDATE downloads
                    SET downloaded_bytes = $downloaded, total_bytes = COALESCE($total, total_bytes), updated_utc = $updated
                    WHERE id = $id;
                    """;
            }

            cmd.Parameters.AddWithValue("$id", downloadId.ToString("D"));
            cmd.Parameters.AddWithValue("$downloaded", downloadedBytes);
            cmd.Parameters.AddWithValue("$total", totalBytes.HasValue ? totalBytes.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<DownloadJob?> GetDownloadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM downloads WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadDownloadJob(reader) : null;
    }

    public async Task<IReadOnlyList<DownloadJob>> GetAllDownloadsAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DownloadJob>();
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM downloads ORDER BY sort_order ASC, created_utc ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadDownloadJob(reader));
        }

        return list;
    }

    public async Task DeleteDownloadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM downloads WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id.ToString("D"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== Segments ====================

    public async Task SaveSegmentsAsync(
        Guid downloadId,
        IReadOnlyList<SegmentCheckpoint> segments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segments);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await using (var deleteCmd = conn.CreateCommand())
            {
                deleteCmd.Transaction = tx;
                deleteCmd.CommandText = "DELETE FROM download_segments WHERE download_id = $id;";
                deleteCmd.Parameters.AddWithValue("$id", downloadId.ToString("D"));
                await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (segments.Count > 0)
            {
                await using var insertCmd = conn.CreateCommand();
                insertCmd.Transaction = tx;
                insertCmd.CommandText = """
                    INSERT INTO download_segments (download_id, segment_id, start_offset, position_offset, end_offset, state)
                    VALUES ($did, $sid, $start, $pos, $end, $state);
                    """;
                var pDid = insertCmd.Parameters.Add("$did", SqliteType.Text);
                var pSid = insertCmd.Parameters.Add("$sid", SqliteType.Integer);
                var pStart = insertCmd.Parameters.Add("$start", SqliteType.Integer);
                var pPos = insertCmd.Parameters.Add("$pos", SqliteType.Integer);
                var pEnd = insertCmd.Parameters.Add("$end", SqliteType.Integer);
                var pState = insertCmd.Parameters.Add("$state", SqliteType.Integer);
                pDid.Value = downloadId.ToString("D");

                foreach (var seg in segments)
                {
                    pSid.Value = seg.Id;
                    pStart.Value = seg.Start;
                    pPos.Value = seg.Position;
                    pEnd.Value = seg.End;
                    pState.Value = (int)seg.State;
                    await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<SegmentCheckpoint>> GetSegmentsAsync(
        Guid downloadId,
        CancellationToken cancellationToken = default)
    {
        var list = new List<SegmentCheckpoint>();
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT segment_id, start_offset, position_offset, end_offset, state
            FROM download_segments
            WHERE download_id = $id
            ORDER BY start_offset ASC;
            """;
        cmd.Parameters.AddWithValue("$id", downloadId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new SegmentCheckpoint(
                reader.GetInt32(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                (SegmentState)reader.GetInt32(4)));
        }

        return list;
    }

    public async Task<IReadOnlyList<Guid>> RecoverInterruptedDownloadsAsync(
        bool requeueInterrupted,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var recovered = new List<Guid>();
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.Transaction = tx;
                if (requeueInterrupted)
                {
                    selectCmd.CommandText = """
                        SELECT id FROM downloads
                        WHERE status IN ($probing, $downloading)
                           OR (status = $paused AND pause_reason = $interrupted);
                        """;
                    selectCmd.Parameters.AddWithValue("$paused", (int)DownloadStatus.Paused);
                    selectCmd.Parameters.AddWithValue("$interrupted", (int)PauseReason.Interrupted);
                }
                else
                {
                    selectCmd.CommandText = "SELECT id FROM downloads WHERE status IN ($probing, $downloading);";
                }

                selectCmd.Parameters.AddWithValue("$probing", (int)DownloadStatus.Probing);
                selectCmd.Parameters.AddWithValue("$downloading", (int)DownloadStatus.Downloading);
                await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    recovered.Add(Guid.Parse(reader.GetString(0)));
                }
            }

            if (recovered.Count > 0)
            {
                int targetStatus = (int)(requeueInterrupted ? DownloadStatus.Queued : DownloadStatus.Paused);
                int pauseReason = (int)(requeueInterrupted ? PauseReason.None : PauseReason.Interrupted);
                await using (var updateJobs = conn.CreateCommand())
                {
                    updateJobs.Transaction = tx;
                    if (requeueInterrupted)
                    {
                        updateJobs.CommandText = """
                            UPDATE downloads
                            SET status = $target, pause_reason = $pause_reason, updated_utc = $updated
                            WHERE status IN ($probing, $downloading)
                               OR (status = $paused AND pause_reason = $interrupted);
                            """;
                        updateJobs.Parameters.AddWithValue("$paused", (int)DownloadStatus.Paused);
                        updateJobs.Parameters.AddWithValue("$interrupted", (int)PauseReason.Interrupted);
                    }
                    else
                    {
                        updateJobs.CommandText = """
                            UPDATE downloads
                            SET status = $target, pause_reason = $pause_reason, updated_utc = $updated
                            WHERE status IN ($probing, $downloading);
                            """;
                    }

                    updateJobs.Parameters.AddWithValue("$target", targetStatus);
                    updateJobs.Parameters.AddWithValue("$pause_reason", pauseReason);
                    updateJobs.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
                    updateJobs.Parameters.AddWithValue("$probing", (int)DownloadStatus.Probing);
                    updateJobs.Parameters.AddWithValue("$downloading", (int)DownloadStatus.Downloading);
                    await updateJobs.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var updateSegs = conn.CreateCommand())
                {
                    updateSegs.Transaction = tx;
                    updateSegs.CommandText = """
                        UPDATE download_segments
                        SET state = $pending
                        WHERE state = $active;
                        """;
                    updateSegs.Parameters.AddWithValue("$pending", (int)SegmentState.Pending);
                    updateSegs.Parameters.AddWithValue("$active", (int)SegmentState.Active);
                    await updateSegs.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return recovered;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== Queues ====================

    public async Task<IReadOnlyList<DownloadQueue>> GetAllQueuesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DownloadQueue>();
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM queues ORDER BY is_default DESC, name ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadQueue(reader));
        }

        return list;
    }

    public async Task<DownloadQueue?> GetQueueAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM queues WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadQueue(reader) : null;
    }

    public async Task UpsertQueueAsync(DownloadQueue queue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO queues (
                    id, name, max_concurrent, is_default, schedule_enabled,
                    schedule_start_time, schedule_stop_time, schedule_days_mask, stop_action,
                    is_manually_stopped
                ) VALUES (
                    $id, $name, $max_concurrent, $is_default, $schedule_enabled,
                    $start_time, $stop_time, $days_mask, $stop_action,
                    $is_manually_stopped
                )
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    max_concurrent = excluded.max_concurrent,
                    is_default = excluded.is_default,
                    schedule_enabled = excluded.schedule_enabled,
                    schedule_start_time = excluded.schedule_start_time,
                    schedule_stop_time = excluded.schedule_stop_time,
                    schedule_days_mask = excluded.schedule_days_mask,
                    stop_action = excluded.stop_action,
                    is_manually_stopped = excluded.is_manually_stopped;
                """;
            cmd.Parameters.AddWithValue("$id", queue.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$name", queue.Name);
            cmd.Parameters.AddWithValue("$max_concurrent", queue.EffectiveMaxConcurrentDownloads);
            cmd.Parameters.AddWithValue("$is_default", queue.IsDefault ? 1 : 0);
            cmd.Parameters.AddWithValue("$schedule_enabled", queue.ScheduleEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$start_time", queue.ScheduleStartTime.HasValue ? queue.ScheduleStartTime.Value.ToString("HH:mm:ss") : DBNull.Value);
            cmd.Parameters.AddWithValue("$stop_time", queue.ScheduleStopTime.HasValue ? queue.ScheduleStopTime.Value.ToString("HH:mm:ss") : DBNull.Value);
            cmd.Parameters.AddWithValue("$days_mask", queue.ScheduleDaysMask);
            cmd.Parameters.AddWithValue("$stop_action", (int)queue.StopAction);
            cmd.Parameters.AddWithValue("$is_manually_stopped", queue.IsManuallyStopped ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task DeleteQueueAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            string? defaultQueueId = null;
            await using (var findDefault = conn.CreateCommand())
            {
                findDefault.Transaction = tx;
                findDefault.CommandText = "SELECT id FROM queues WHERE is_default = 1 LIMIT 1;";
                defaultQueueId = (await findDefault.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString();
            }

            if (!string.IsNullOrWhiteSpace(defaultQueueId) &&
                !string.Equals(defaultQueueId, id.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                await using var reassignCmd = conn.CreateCommand();
                reassignCmd.Transaction = tx;
                reassignCmd.CommandText = "UPDATE downloads SET queue_id = $default_id WHERE queue_id = $id;";
                reassignCmd.Parameters.AddWithValue("$default_id", defaultQueueId);
                reassignCmd.Parameters.AddWithValue("$id", id.ToString("D"));
                await reassignCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM queues WHERE id = $id AND is_default = 0;";
                cmd.Parameters.AddWithValue("$id", id.ToString("D"));
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== Categories ====================

    public async Task<IReadOnlyList<DownloadCategory>> GetAllCategoriesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DownloadCategory>();
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM categories ORDER BY is_default DESC, name ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string extJson = GetString(reader, "extensions_json");
            var exts = JsonSerializer.Deserialize<List<string>>(extJson, JsonOptions) ?? [];
            list.Add(new DownloadCategory(
                Guid.Parse(GetString(reader, "id")),
                GetString(reader, "name"),
                GetNullableString(reader, "save_directory"),
                exts,
                GetInt32(reader, "is_default") != 0));
        }

        return list;
    }

    public async Task UpsertCategoryAsync(DownloadCategory category, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(category);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO categories (id, name, save_directory, extensions_json, is_default)
                VALUES ($id, $name, $save_dir, $exts, $is_default)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    save_directory = excluded.save_directory,
                    extensions_json = excluded.extensions_json,
                    is_default = excluded.is_default;
                """;
            cmd.Parameters.AddWithValue("$id", category.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$name", category.Name);
            cmd.Parameters.AddWithValue("$save_dir", string.IsNullOrWhiteSpace(category.SaveDirectory) ? DBNull.Value : category.SaveDirectory);
            cmd.Parameters.AddWithValue("$exts", JsonSerializer.Serialize(category.Extensions, JsonOptions));
            cmd.Parameters.AddWithValue("$is_default", category.IsDefault ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task DeleteCategoryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            string? defaultCategoryId = null;
            await using (var findDefault = conn.CreateCommand())
            {
                findDefault.Transaction = tx;
                findDefault.CommandText = "SELECT id FROM categories WHERE is_default = 1 LIMIT 1;";
                defaultCategoryId = (await findDefault.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString();
            }

            if (!string.IsNullOrWhiteSpace(defaultCategoryId) &&
                !string.Equals(defaultCategoryId, id.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                await using var reassignCmd = conn.CreateCommand();
                reassignCmd.Transaction = tx;
                reassignCmd.CommandText = "UPDATE downloads SET category_id = $default_id WHERE category_id = $id;";
                reassignCmd.Parameters.AddWithValue("$default_id", defaultCategoryId);
                reassignCmd.Parameters.AddWithValue("$id", id.ToString("D"));
                await reassignCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM categories WHERE id = $id AND is_default = 0;";
                cmd.Parameters.AddWithValue("$id", id.ToString("D"));
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== Proxy Rules ====================

    public async Task<IReadOnlyList<ProxyRule>> GetAllProxyRulesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<ProxyRule>();
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM proxy_rules ORDER BY priority ASC, created_utc ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string? storedPass = GetNullableString(reader, "proxy_password");
            string? plainPass = storedPass is null ? null : _secretProtector.Unprotect(storedPass);
            var proxy = new ProxyConfig(
                (ProxyMode)GetInt32(reader, "proxy_mode"),
                GetNullableString(reader, "proxy_host"),
                GetInt32(reader, "proxy_port"),
                GetNullableString(reader, "proxy_username"),
                string.IsNullOrEmpty(plainPass) ? null : plainPass);
            list.Add(new ProxyRule(
                Guid.Parse(GetString(reader, "id")),
                GetString(reader, "name"),
                GetString(reader, "pattern"),
                GetInt32(reader, "priority"),
                GetInt32(reader, "is_enabled") != 0,
                proxy,
                DateTimeOffset.Parse(GetString(reader, "created_utc"))));
        }

        return list;
    }

    public async Task UpsertProxyRuleAsync(ProxyRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO proxy_rules (
                    id, name, pattern, priority, is_enabled,
                    proxy_mode, proxy_host, proxy_port, proxy_username, proxy_password, created_utc
                ) VALUES (
                    $id, $name, $pattern, $priority, $is_enabled,
                    $proxy_mode, $proxy_host, $proxy_port, $proxy_username, $proxy_password, $created_utc
                )
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    pattern = excluded.pattern,
                    priority = excluded.priority,
                    is_enabled = excluded.is_enabled,
                    proxy_mode = excluded.proxy_mode,
                    proxy_host = excluded.proxy_host,
                    proxy_port = excluded.proxy_port,
                    proxy_username = excluded.proxy_username,
                    proxy_password = excluded.proxy_password;
                """;
            cmd.Parameters.AddWithValue("$id", rule.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$name", rule.Name);
            cmd.Parameters.AddWithValue("$pattern", rule.Pattern);
            cmd.Parameters.AddWithValue("$priority", rule.Priority);
            cmd.Parameters.AddWithValue("$is_enabled", rule.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$proxy_mode", (int)rule.Proxy.Mode);
            cmd.Parameters.AddWithValue("$proxy_host", (object?)rule.Proxy.Host ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$proxy_port", rule.Proxy.Port);
            cmd.Parameters.AddWithValue("$proxy_username", (object?)rule.Proxy.Username ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$proxy_password", ProtectOptional(rule.Proxy.Password));
            cmd.Parameters.AddWithValue("$created_utc", rule.CreatedUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task DeleteProxyRuleAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM proxy_rules WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id.ToString("D"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== Site Logins ====================

    public async Task<IReadOnlyList<SiteLogin>> GetAllSiteLoginsAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<SiteLogin>();
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM site_logins ORDER BY host_pattern ASC, created_utc ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string? storedPass = GetNullableString(reader, "password");
            string plainPass = string.IsNullOrEmpty(storedPass)
                ? string.Empty
                : (_secretProtector.Unprotect(storedPass) ?? string.Empty);

            list.Add(new SiteLogin(
                Guid.Parse(GetString(reader, "id")),
                GetString(reader, "name"),
                GetString(reader, "host_pattern"),
                GetString(reader, "username"),
                plainPass,
                GetInt32(reader, "is_enabled") != 0,
                DateTimeOffset.Parse(GetString(reader, "created_utc"))));
        }

        return list;
    }

    public async Task UpsertSiteLoginAsync(SiteLogin login, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(login);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO site_logins (id, name, host_pattern, username, password, is_enabled, created_utc)
                VALUES ($id, $name, $host_pattern, $username, $password, $is_enabled, $created_utc)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    host_pattern = excluded.host_pattern,
                    username = excluded.username,
                    password = excluded.password,
                    is_enabled = excluded.is_enabled;
                """;
            cmd.Parameters.AddWithValue("$id", login.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$name", login.Name);
            cmd.Parameters.AddWithValue("$host_pattern", login.HostPattern);
            cmd.Parameters.AddWithValue("$username", login.Username);
            cmd.Parameters.AddWithValue("$password", _secretProtector.Protect(login.Password));
            cmd.Parameters.AddWithValue("$is_enabled", login.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$created_utc", login.CreatedUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task DeleteSiteLoginAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM site_logins WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id.ToString("D"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== Settings ====================

    public async Task<AppSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = 'app_settings';";
        object? raw = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (raw is string json && !string.IsNullOrWhiteSpace(json))
        {
            var parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (parsed is not null)
            {
                return parsed;
            }
        }

        return new AppSettings { DefaultDownloadDirectory = _defaultDownloadDirectory };
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO settings (key, value) VALUES ('app_settings', $val)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            cmd.Parameters.AddWithValue("$val", JsonSerializer.Serialize(settings, JsonOptions));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ==================== Helpers ====================

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(conn, "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;", cancellationToken)
            .ConfigureAwait(false);
        return conn;
    }

    private async Task RunMigrationsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        int userVersion;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA user_version;";
            userVersion = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);
        }

        if (userVersion >= CurrentSchemaVersion)
        {
            return;
        }

        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (userVersion < 1)
        {
            if (!await ColumnExistsAsync(conn, tx, "downloads", "pause_reason", cancellationToken).ConfigureAwait(false))
            {
                await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE downloads ADD COLUMN pause_reason INTEGER NOT NULL DEFAULT 0;", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!await ColumnExistsAsync(conn, tx, "queues", "is_manually_stopped", cancellationToken).ConfigureAwait(false))
            {
                await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE queues ADD COLUMN is_manually_stopped INTEGER NOT NULL DEFAULT 0;", cancellationToken)
                    .ConfigureAwait(false);
            }

            // One-time secret protection pass for existing legacy v1.0.0 plaintext rows.
            await ProtectExistingDownloadSecretsAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            await ProtectExistingProxyRuleSecretsAsync(conn, tx, cancellationToken).ConfigureAwait(false);

            await ExecuteNonQueryAsync(conn, tx, "PRAGMA user_version = 1;", cancellationToken)
                .ConfigureAwait(false);
        }

        if (userVersion < 2)
        {
            if (!await ColumnExistsAsync(conn, tx, "downloads", "file_name_user_specified", cancellationToken).ConfigureAwait(false))
            {
                await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE downloads ADD COLUMN file_name_user_specified INTEGER NOT NULL DEFAULT 0;", cancellationToken)
                    .ConfigureAwait(false);
            }

            await ExecuteNonQueryAsync(conn, tx, "PRAGMA user_version = 2;", cancellationToken)
                .ConfigureAwait(false);
        }

        if (userVersion < 3)
        {
            await ExecuteNonQueryAsync(conn, tx, """
                CREATE TABLE IF NOT EXISTS site_logins (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    host_pattern TEXT NOT NULL,
                    username TEXT NOT NULL,
                    password TEXT NOT NULL,
                    is_enabled INTEGER NOT NULL,
                    created_utc TEXT NOT NULL
                );
                """, cancellationToken).ConfigureAwait(false);

            if (!await ColumnExistsAsync(conn, tx, "downloads", "expected_checksum", cancellationToken).ConfigureAwait(false))
            {
                await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE downloads ADD COLUMN expected_checksum TEXT NULL;", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!await ColumnExistsAsync(conn, tx, "downloads", "computed_checksum", cancellationToken).ConfigureAwait(false))
            {
                await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE downloads ADD COLUMN computed_checksum TEXT NULL;", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!await ColumnExistsAsync(conn, tx, "downloads", "checksum_status", cancellationToken).ConfigureAwait(false))
            {
                await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE downloads ADD COLUMN checksum_status INTEGER NOT NULL DEFAULT 0;", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!await ColumnExistsAsync(conn, tx, "downloads", "warning_message", cancellationToken).ConfigureAwait(false))
            {
                await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE downloads ADD COLUMN warning_message TEXT NULL;", cancellationToken)
                    .ConfigureAwait(false);
            }

            await ExecuteNonQueryAsync(conn, tx, $"PRAGMA user_version = {CurrentSchemaVersion};", cancellationToken)
                .ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ProtectExistingDownloadSecretsAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken cancellationToken)
    {
        var updates = new List<(string Id, string HeadersJson, string? ProxyPass)>();
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = "SELECT id, headers_json, proxy_password FROM downloads;";
            await using var r = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string id = r.GetString(0);
                string headersRaw = r.IsDBNull(1) ? "{}" : r.GetString(1);
                string? passRaw = r.IsDBNull(2) ? null : r.GetString(2);

                string newHeaders = (!string.IsNullOrWhiteSpace(headersRaw) &&
                                     headersRaw != "{}" &&
                                     !headersRaw.StartsWith(DpapiSecretProtector.Prefix, StringComparison.Ordinal))
                    ? _secretProtector.Protect(headersRaw)
                    : headersRaw;
                string? newPass = (string.IsNullOrEmpty(passRaw) ||
                                   passRaw.StartsWith(DpapiSecretProtector.Prefix, StringComparison.Ordinal))
                    ? passRaw
                    : _secretProtector.Protect(passRaw);

                if (!string.Equals(newHeaders, headersRaw, StringComparison.Ordinal) ||
                    !string.Equals(newPass, passRaw, StringComparison.Ordinal))
                {
                    updates.Add((id, newHeaders, newPass));
                }
            }
        }

        foreach (var (id, headersJson, proxyPass) in updates)
        {
            await using var updateCmd = conn.CreateCommand();
            updateCmd.Transaction = tx;
            updateCmd.CommandText = "UPDATE downloads SET headers_json = $headers, proxy_password = $pass WHERE id = $id;";
            updateCmd.Parameters.AddWithValue("$id", id);
            updateCmd.Parameters.AddWithValue("$headers", headersJson);
            updateCmd.Parameters.AddWithValue("$pass", (object?)proxyPass ?? DBNull.Value);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ProtectExistingProxyRuleSecretsAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken cancellationToken)
    {
        var updates = new List<(string Id, string ProxyPass)>();
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = "SELECT id, proxy_password FROM proxy_rules WHERE proxy_password IS NOT NULL AND proxy_password != '';";
            await using var r = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string id = r.GetString(0);
                string passRaw = r.GetString(1);
                if (passRaw.StartsWith(DpapiSecretProtector.Prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string newPass = _secretProtector.Protect(passRaw);
                if (!string.Equals(newPass, passRaw, StringComparison.Ordinal))
                {
                    updates.Add((id, newPass));
                }
            }
        }

        foreach (var (id, proxyPass) in updates)
        {
            await using var updateCmd = conn.CreateCommand();
            updateCmd.Transaction = tx;
            updateCmd.CommandText = "UPDATE proxy_rules SET proxy_password = $pass WHERE id = $id;";
            updateCmd.Parameters.AddWithValue("$id", id);
            updateCmd.Parameters.AddWithValue("$pass", proxyPass);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ColumnExistsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string tableName,
        string columnName,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(r.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection conn, SqliteTransaction tx, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private object ProtectOptional(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return DBNull.Value;
        }

        return _secretProtector.Protect(value);
    }

    private string ProtectHeaders(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count == 0)
        {
            return "{}";
        }

        string json = JsonSerializer.Serialize(headers, JsonOptions);
        return _secretProtector.Protect(json);
    }

    private Dictionary<string, string> UnprotectHeaders(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored) || stored == "{}")
        {
            return [];
        }

        string? plainJson = _secretProtector.Unprotect(stored);
        if (string.IsNullOrWhiteSpace(plainJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(plainJson, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string GetString(SqliteDataReader r, string col) => r.GetString(r.GetOrdinal(col));
    private static string? GetNullableString(SqliteDataReader r, string col)
    {
        int idx = r.GetOrdinal(col);
        return r.IsDBNull(idx) ? null : r.GetString(idx);
    }
    private static int GetInt32(SqliteDataReader r, string col) => r.GetInt32(r.GetOrdinal(col));
    private static long GetInt64(SqliteDataReader r, string col) => r.GetInt64(r.GetOrdinal(col));
    private static long? GetNullableInt64(SqliteDataReader r, string col)
    {
        int idx = r.GetOrdinal(col);
        return r.IsDBNull(idx) ? null : r.GetInt64(idx);
    }
    private static bool TryGetOrdinal(SqliteDataReader r, string col, out int ordinal)
    {
        for (int i = 0; i < r.FieldCount; i++)
        {
            if (string.Equals(r.GetName(i), col, StringComparison.OrdinalIgnoreCase))
            {
                ordinal = i;
                return true;
            }
        }

        ordinal = -1;
        return false;
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SeedDefaultsIfEmptyAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        // Seed default queues.
        await using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = "SELECT COUNT(1) FROM queues;";
            long count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (count == 0)
            {
                var mainQueue = new DownloadQueue(Guid.Parse("11111111-1111-1111-1111-111111111101"), "Main Queue", 3, IsDefault: true);
                var secondaryQueue = new DownloadQueue(Guid.Parse("11111111-1111-1111-1111-111111111102"), "Secondary Queue", 2, IsDefault: false);
                await InsertQueueRawAsync(conn, mainQueue, cancellationToken).ConfigureAwait(false);
                await InsertQueueRawAsync(conn, secondaryQueue, cancellationToken).ConfigureAwait(false);
            }
        }

        // Seed default categories.
        await using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = "SELECT COUNT(1) FROM categories;";
            long count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (count == 0)
            {
                DownloadCategory[] defaults =
                [
                    new(Guid.Parse("22222222-2222-2222-2222-222222222201"), "General", null, [], IsDefault: true),
                    new(Guid.Parse("22222222-2222-2222-2222-222222222202"), "Compressed", null, [".zip", ".rar", ".7z", ".tar", ".gz", ".xz", ".bz2", ".tar.gz", ".tar.xz", ".tar.bz2"]),
                    new(Guid.Parse("22222222-2222-2222-2222-222222222203"), "Programs", null, [".exe", ".msi", ".msix", ".dmg", ".deb", ".rpm", ".apk", ".appimage"]),
                    new(Guid.Parse("22222222-2222-2222-2222-222222222204"), "Documents", null, [".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".epub", ".md"]),
                    new(Guid.Parse("22222222-2222-2222-2222-222222222205"), "Videos", null, [".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv", ".flv"]),
                    new(Guid.Parse("22222222-2222-2222-2222-222222222206"), "Music", null, [".mp3", ".flac", ".wav", ".aac", ".ogg", ".m4a", ".opus"]),
                    new(Guid.Parse("22222222-2222-2222-2222-222222222207"), "Images", null, [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".svg", ".iso", ".img"])
                ];

                foreach (var cat in defaults)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO categories (id, name, save_directory, extensions_json, is_default)
                        VALUES ($id, $name, NULL, $exts, $is_default);
                        """;
                    cmd.Parameters.AddWithValue("$id", cat.Id.ToString("D"));
                    cmd.Parameters.AddWithValue("$name", cat.Name);
                    cmd.Parameters.AddWithValue("$exts", JsonSerializer.Serialize(cat.Extensions, JsonOptions));
                    cmd.Parameters.AddWithValue("$is_default", cat.IsDefault ? 1 : 0);
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task InsertQueueRawAsync(SqliteConnection conn, DownloadQueue queue, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO queues (id, name, max_concurrent, is_default, schedule_enabled, schedule_start_time, schedule_stop_time, schedule_days_mask, stop_action, is_manually_stopped)
            VALUES ($id, $name, $max_concurrent, $is_default, 0, NULL, NULL, $days_mask, $stop_action, $is_manually_stopped);
            """;
        cmd.Parameters.AddWithValue("$id", queue.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$name", queue.Name);
        cmd.Parameters.AddWithValue("$max_concurrent", queue.EffectiveMaxConcurrentDownloads);
        cmd.Parameters.AddWithValue("$is_default", queue.IsDefault ? 1 : 0);
        cmd.Parameters.AddWithValue("$days_mask", queue.ScheduleDaysMask);
        cmd.Parameters.AddWithValue("$stop_action", (int)queue.StopAction);
        cmd.Parameters.AddWithValue("$is_manually_stopped", queue.IsManuallyStopped ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private void BindDownloadParameters(SqliteCommand cmd, DownloadJob job)
    {
        cmd.Parameters.AddWithValue("$id", job.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$url", job.Url.AbsoluteUri);
        cmd.Parameters.AddWithValue("$final_url", job.FinalUrl is not null ? job.FinalUrl.AbsoluteUri : DBNull.Value);
        cmd.Parameters.AddWithValue("$destination_path", job.DestinationPath);
        cmd.Parameters.AddWithValue("$temp_file_path", job.TempFilePath);
        cmd.Parameters.AddWithValue("$file_name", job.FileName);
        cmd.Parameters.AddWithValue("$category_id", job.CategoryId.ToString("D"));
        cmd.Parameters.AddWithValue("$queue_id", job.QueueId.ToString("D"));
        cmd.Parameters.AddWithValue("$status", (int)job.Status);
        cmd.Parameters.AddWithValue("$total_bytes", job.TotalBytes.HasValue ? job.TotalBytes.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$downloaded_bytes", job.DownloadedBytes);
        cmd.Parameters.AddWithValue("$supports_range", job.SupportsRange ? 1 : 0);
        cmd.Parameters.AddWithValue("$etag", (object?)job.ETag ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$last_modified", job.LastModified.HasValue ? job.LastModified.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$content_type", (object?)job.ContentType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$headers_json", ProtectHeaders(job.Headers));
        cmd.Parameters.AddWithValue("$proxy_mode", (int)job.Proxy.Mode);
        cmd.Parameters.AddWithValue("$proxy_host", (object?)job.Proxy.Host ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$proxy_port", job.Proxy.Port);
        cmd.Parameters.AddWithValue("$proxy_username", (object?)job.Proxy.Username ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$proxy_password", ProtectOptional(job.Proxy.Password));
        cmd.Parameters.AddWithValue("$is_proxy_overridden", job.IsProxyOverridden ? 1 : 0);
        cmd.Parameters.AddWithValue("$max_connections", job.MaxConnections);
        cmd.Parameters.AddWithValue("$rate_limit_bps", job.PerDownloadRateLimitBytesPerSecond);
        cmd.Parameters.AddWithValue("$error_code", (object?)job.ErrorCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$error_message", (object?)job.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created_utc", job.CreatedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$updated_utc", job.UpdatedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$completed_utc", job.CompletedUtc.HasValue ? job.CompletedUtc.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$sort_order", job.SortOrder);
        cmd.Parameters.AddWithValue("$pause_reason", (int)job.PauseReason);
        cmd.Parameters.AddWithValue("$file_name_user_specified", job.FileNameUserSpecified ? 1 : 0);
        cmd.Parameters.AddWithValue("$expected_checksum", (object?)job.ExpectedChecksum ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$computed_checksum", (object?)job.ComputedChecksum ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$checksum_status", (int)job.ChecksumStatus);
        cmd.Parameters.AddWithValue("$warning_message", (object?)job.WarningMessage ?? DBNull.Value);
    }

    private DownloadJob ReadDownloadJob(SqliteDataReader r)
    {
        var headers = UnprotectHeaders(GetNullableString(r, "headers_json"));
        string? storedPass = GetNullableString(r, "proxy_password");
        string? plainPass = storedPass is null ? null : _secretProtector.Unprotect(storedPass);

        var proxy = new ProxyConfig(
            (ProxyMode)GetInt32(r, "proxy_mode"),
            GetNullableString(r, "proxy_host"),
            GetInt32(r, "proxy_port"),
            GetNullableString(r, "proxy_username"),
            string.IsNullOrEmpty(plainPass) ? null : plainPass);

        string? finalUrlStr = GetNullableString(r, "final_url");
        string? lastModStr = GetNullableString(r, "last_modified");
        string? completedStr = GetNullableString(r, "completed_utc");
        PauseReason pauseReason = TryGetOrdinal(r, "pause_reason", out int prIdx) && !r.IsDBNull(prIdx)
            ? (PauseReason)r.GetInt32(prIdx)
            : PauseReason.None;
        bool fileNameUserSpecified = TryGetOrdinal(r, "file_name_user_specified", out int fnIdx) && !r.IsDBNull(fnIdx) && r.GetInt32(fnIdx) != 0;
        string? expectedChecksum = TryGetOrdinal(r, "expected_checksum", out int ecIdx) && !r.IsDBNull(ecIdx) ? r.GetString(ecIdx) : null;
        string? computedChecksum = TryGetOrdinal(r, "computed_checksum", out int ccIdx) && !r.IsDBNull(ccIdx) ? r.GetString(ccIdx) : null;
        ChecksumStatus checksumStatus = TryGetOrdinal(r, "checksum_status", out int csIdx) && !r.IsDBNull(csIdx)
            ? (ChecksumStatus)r.GetInt32(csIdx)
            : ChecksumStatus.None;
        string? warningMessage = TryGetOrdinal(r, "warning_message", out int wmIdx) && !r.IsDBNull(wmIdx) ? r.GetString(wmIdx) : null;

        return new DownloadJob(
            Id: Guid.Parse(GetString(r, "id")),
            Url: new Uri(GetString(r, "url")),
            FinalUrl: finalUrlStr is null ? null : new Uri(finalUrlStr),
            DestinationPath: GetString(r, "destination_path"),
            TempFilePath: GetString(r, "temp_file_path"),
            FileName: GetString(r, "file_name"),
            CategoryId: Guid.Parse(GetString(r, "category_id")),
            QueueId: Guid.Parse(GetString(r, "queue_id")),
            Status: (DownloadStatus)GetInt32(r, "status"),
            TotalBytes: GetNullableInt64(r, "total_bytes"),
            DownloadedBytes: GetInt64(r, "downloaded_bytes"),
            SupportsRange: GetInt32(r, "supports_range") != 0,
            ETag: GetNullableString(r, "etag"),
            LastModified: lastModStr is null ? null : DateTimeOffset.Parse(lastModStr),
            ContentType: GetNullableString(r, "content_type"),
            Headers: headers,
            Proxy: proxy,
            IsProxyOverridden: GetInt32(r, "is_proxy_overridden") != 0,
            MaxConnections: GetInt32(r, "max_connections"),
            PerDownloadRateLimitBytesPerSecond: GetInt64(r, "rate_limit_bps"),
            ErrorCode: GetNullableString(r, "error_code"),
            ErrorMessage: GetNullableString(r, "error_message"),
            CreatedUtc: DateTimeOffset.Parse(GetString(r, "created_utc")),
            UpdatedUtc: DateTimeOffset.Parse(GetString(r, "updated_utc")),
            CompletedUtc: completedStr is null ? null : DateTimeOffset.Parse(completedStr),
            SortOrder: GetInt32(r, "sort_order"),
            PauseReason: pauseReason,
            FileNameUserSpecified: fileNameUserSpecified,
            ExpectedChecksum: expectedChecksum,
            ComputedChecksum: computedChecksum,
            ChecksumStatus: checksumStatus,
            WarningMessage: warningMessage);
    }

    private static DownloadQueue ReadQueue(SqliteDataReader r)
    {
        string? startStr = GetNullableString(r, "schedule_start_time");
        string? stopStr = GetNullableString(r, "schedule_stop_time");
        bool isManuallyStopped = TryGetOrdinal(r, "is_manually_stopped", out int msIdx) && !r.IsDBNull(msIdx) && r.GetInt32(msIdx) != 0;

        return new DownloadQueue(
            Id: Guid.Parse(GetString(r, "id")),
            Name: GetString(r, "name"),
            MaxConcurrentDownloads: GetInt32(r, "max_concurrent"),
            IsDefault: GetInt32(r, "is_default") != 0,
            ScheduleEnabled: GetInt32(r, "schedule_enabled") != 0,
            ScheduleStartTime: startStr is null ? null : TimeOnly.Parse(startStr),
            ScheduleStopTime: stopStr is null ? null : TimeOnly.Parse(stopStr),
            ScheduleDaysMask: GetInt32(r, "schedule_days_mask"),
            StopAction: (QueueStopAction)GetInt32(r, "stop_action"),
            IsManuallyStopped: isManuallyStopped);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _writeGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
