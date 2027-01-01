using System.Collections.Concurrent;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Core.Proxy;
using Flowpull.Core.Scheduling;
using Flowpull.Engine;
using Flowpull.Engine.Models;
using Flowpull.Engine.RateLimiting;

namespace Flowpull.Core;

/// <summary>
/// Optional engine tuning overrides (primarily used by tests for fast timings).
/// </summary>
public sealed record DownloadEngineOptions
{
    public long? MinSplitSizeBytes { get; init; }
    public TimeSpan? StallTimeout { get; init; }
    public TimeSpan? AdaptiveEvaluationInterval { get; init; }
    public TimeSpan? InitialBackoff { get; init; }
    public TimeSpan? MaxBackoff { get; init; }
    public int? MaxRetriesPerSegment { get; init; }
}

/// <summary>
/// High-level orchestrator tying together SQLite WAL persistence, queue concurrency,
/// scheduling, domain auto-proxy rules, rate limiting, and <see cref="DownloadEngine"/>.
/// </summary>
public sealed class DownloadManager : IDownloadQueueController, IAsyncDisposable
{
    private readonly FlowpullDbStore _store;
    private readonly DownloadEngine _engine;
    private readonly DownloadEngineOptions? _engineOverrides;
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);

    private readonly ConcurrentDictionary<Guid, ActiveExecution> _activeExecutions = new();
    private readonly ConcurrentDictionary<Guid, double> _liveSpeeds = new();
    private readonly ConcurrentDictionary<Guid, bool> _stoppedQueues = new();

    private int _nextSortOrder;
    private bool _isShuttingDown;

    public DownloadManager(
        FlowpullDbStore store,
        TimeProvider? timeProvider = null,
        DownloadEngineOptions? engineOverrides = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _engineOverrides = engineOverrides;
        GlobalRateLimiter = new ByteRateLimiter(0);
        _engine = new DownloadEngine(GlobalRateLimiter);
        Scheduler = new QueueScheduler(_store, this, timeProvider);
    }

    public FlowpullDbStore Store => _store;
    public ByteRateLimiter GlobalRateLimiter { get; }
    public QueueScheduler Scheduler { get; }

    public event EventHandler<DownloadJob>? JobAdded;
    public event EventHandler<DownloadJob>? JobUpdated;
    public event EventHandler<Guid>? JobRemoved;
    public event EventHandler<DownloadProgressSnapshot>? ProgressUpdated;
    public event EventHandler<double>? AggregateSpeedUpdated;

    public async Task InitializeAsync(
        bool autoResumeInterrupted = false,
        bool startScheduler = true,
        CancellationToken cancellationToken = default)
    {
        await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var settings = await _store.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        GlobalRateLimiter.UpdateLimit(settings.GlobalRateLimitBytesPerSecond);

        await _store.RecoverInterruptedDownloadsAsync(autoResumeInterrupted, cancellationToken).ConfigureAwait(false);

        var existing = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        _nextSortOrder = existing.Count == 0 ? 1 : existing.Max(j => j.SortOrder) + 1;

        if (startScheduler)
        {
            Scheduler.Start();
        }

        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DownloadJob> AddDownloadAsync(AddDownloadOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Url);

        var settings = await _store.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var categories = await _store.GetAllCategoriesAsync(cancellationToken).ConfigureAwait(false);
        var queues = await _store.GetAllQueuesAsync(cancellationToken).ConfigureAwait(false);
        var rules = await _store.GetAllProxyRulesAsync(cancellationToken).ConfigureAwait(false);
        var existingJobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);

        string fileName = DetermineFileName(options.Url, options.FileName);
        var category = ResolveCategory(options.CategoryId, fileName, categories);
        var queue = ResolveQueue(options.QueueId, queues);
        var proxyResolution = ProxyRuleMatcher.Resolve(options.Url, rules, settings.DefaultProxy, options.ProxyOverride);

        string destDir = !string.IsNullOrWhiteSpace(options.DestinationDirectory)
            ? options.DestinationDirectory
            : (!string.IsNullOrWhiteSpace(category.SaveDirectory) ? category.SaveDirectory! : settings.DefaultDownloadDirectory);

        string destPath = EnsureUniqueDestinationPath(destDir, fileName, existingJobs.Select(j => j.DestinationPath));
        string uniqueFileName = Path.GetFileName(destPath);
        string tempPath = destPath + ".flowpart";
        var now = DateTimeOffset.UtcNow;

        var job = new DownloadJob(
            Id: Guid.NewGuid(),
            Url: options.Url,
            FinalUrl: null,
            DestinationPath: destPath,
            TempFilePath: tempPath,
            FileName: uniqueFileName,
            CategoryId: category.Id,
            QueueId: queue.Id,
            Status: options.StartImmediately ? DownloadStatus.Queued : DownloadStatus.Paused,
            TotalBytes: null,
            DownloadedBytes: 0,
            SupportsRange: false,
            ETag: null,
            LastModified: null,
            ContentType: null,
            Headers: options.Headers is not null ? new Dictionary<string, string>(options.Headers, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(),
            Proxy: proxyResolution.Proxy,
            IsProxyOverridden: proxyResolution.IsManualOverride,
            MaxConnections: Math.Clamp(options.MaxConnections ?? settings.DefaultMaxConnections, 1, 32),
            PerDownloadRateLimitBytesPerSecond: Math.Max(0, options.PerDownloadRateLimitBytesPerSecond ?? 0),
            ErrorCode: null,
            ErrorMessage: null,
            CreatedUtc: now,
            UpdatedUtc: now,
            CompletedUtc: null,
            SortOrder: Interlocked.Increment(ref _nextSortOrder));

        await _store.InsertDownloadAsync(job, cancellationToken).ConfigureAwait(false);
        JobAdded?.Invoke(this, job);

        if (options.StartImmediately)
        {
            await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
        }

        return job;
    }

    public async Task StartOrResumeAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (job is null || job.Status is DownloadStatus.Completed or DownloadStatus.Downloading or DownloadStatus.Probing)
        {
            return;
        }

        _stoppedQueues.TryRemove(job.QueueId, out _);

        var updated = job with
        {
            Status = DownloadStatus.Queued,
            ErrorCode = null,
            ErrorMessage = null,
            UpdatedUtc = DateTimeOffset.UtcNow
        };
        await _store.UpdateDownloadAsync(updated, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, updated);
        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RetryAsync(Guid downloadId, CancellationToken cancellationToken = default) =>
        await StartOrResumeAsync(downloadId, cancellationToken).ConfigureAwait(false);

    public async Task PauseAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        if (_activeExecutions.TryGetValue(downloadId, out var active))
        {
            active.UserPaused = true;
            await active.Cts.CancelAsync().ConfigureAwait(false);
            try
            {
                await active.Task.ConfigureAwait(false);
            }
            catch
            {
            }

            return;
        }

        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (job is not null && job.Status is DownloadStatus.Queued or DownloadStatus.Probing or DownloadStatus.Downloading)
        {
            var paused = job with { Status = DownloadStatus.Paused, UpdatedUtc = DateTimeOffset.UtcNow };
            await _store.UpdateDownloadAsync(paused, cancellationToken).ConfigureAwait(false);
            JobUpdated?.Invoke(this, paused);
        }
    }

    public async Task PauseAllAsync(CancellationToken cancellationToken = default)
    {
        var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.Status is DownloadStatus.Queued or DownloadStatus.Probing or DownloadStatus.Downloading))
        {
            await PauseAsync(job.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ResumeAllAsync(CancellationToken cancellationToken = default)
    {
        _stoppedQueues.Clear();
        var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.Status is DownloadStatus.Paused or DownloadStatus.Failed))
        {
            var updated = job with { Status = DownloadStatus.Queued, ErrorCode = null, ErrorMessage = null, UpdatedUtc = DateTimeOffset.UtcNow };
            await _store.UpdateDownloadAsync(updated, cancellationToken).ConfigureAwait(false);
            JobUpdated?.Invoke(this, updated);
        }

        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelAndRemoveAsync(Guid downloadId, bool deleteFiles = false, CancellationToken cancellationToken = default)
    {
        if (_activeExecutions.TryGetValue(downloadId, out var active))
        {
            active.UserCanceled = true;
            await active.Cts.CancelAsync().ConfigureAwait(false);
            try
            {
                await active.Task.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        await _store.DeleteDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        _liveSpeeds.TryRemove(downloadId, out _);
        RaiseAggregateSpeed();

        if (deleteFiles && job is not null)
        {
            TryDeleteFile(job.TempFilePath);
            TryDeleteFile(job.DestinationPath);
        }

        JobRemoved?.Invoke(this, downloadId);
        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StartQueueAsync(Guid queueId, CancellationToken cancellationToken = default)
    {
        _stoppedQueues.TryRemove(queueId, out _);
        var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.QueueId == queueId && j.Status == DownloadStatus.Paused))
        {
            var queued = job with { Status = DownloadStatus.Queued, UpdatedUtc = DateTimeOffset.UtcNow };
            await _store.UpdateDownloadAsync(queued, cancellationToken).ConfigureAwait(false);
            JobUpdated?.Invoke(this, queued);
        }

        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopQueueAsync(Guid queueId, CancellationToken cancellationToken = default)
    {
        _stoppedQueues[queueId] = true;
        var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.QueueId == queueId && j.Status is DownloadStatus.Probing or DownloadStatus.Downloading))
        {
            await PauseAsync(job.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task UpdateGlobalRateLimitAsync(long bytesPerSecond, CancellationToken cancellationToken = default)
    {
        long normalized = Math.Max(0, bytesPerSecond);
        GlobalRateLimiter.UpdateLimit(normalized);
        var settings = await _store.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        await _store.SaveSettingsAsync(settings with { GlobalRateLimitBytesPerSecond = normalized }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdatePerDownloadProxyAsync(Guid downloadId, ProxyConfig proxy, CancellationToken cancellationToken = default)
    {
        proxy.Validate();
        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        var updated = job with { Proxy = proxy, IsProxyOverridden = true, UpdatedUtc = DateTimeOffset.UtcNow };
        await _store.UpdateDownloadAsync(updated, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, updated);
    }

    public async Task UpdatePerDownloadRateLimitAsync(Guid downloadId, long bytesPerSecond, CancellationToken cancellationToken = default)
    {
        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        var updated = job with { PerDownloadRateLimitBytesPerSecond = Math.Max(0, bytesPerSecond), UpdatedUtc = DateTimeOffset.UtcNow };
        await _store.UpdateDownloadAsync(updated, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, updated);
    }

    public Task<IReadOnlyList<DownloadJob>> GetAllJobsAsync(CancellationToken cancellationToken = default) =>
        _store.GetAllDownloadsAsync(cancellationToken);

    public Task<DownloadJob?> GetJobAsync(Guid downloadId, CancellationToken cancellationToken = default) =>
        _store.GetDownloadAsync(downloadId, cancellationToken);

    public Task<IReadOnlyList<SegmentCheckpoint>> GetSegmentsAsync(Guid downloadId, CancellationToken cancellationToken = default) =>
        _store.GetSegmentsAsync(downloadId, cancellationToken);

    public async Task DispatchQueuesAsync(CancellationToken cancellationToken = default)
    {
        if (_isShuttingDown)
        {
            return;
        }

        await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isShuttingDown)
            {
                return;
            }

            var queues = await _store.GetAllQueuesAsync(cancellationToken).ConfigureAwait(false);
            var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
            var settings = await _store.GetSettingsAsync(cancellationToken).ConfigureAwait(false);

            foreach (var queue in queues)
            {
                if (_stoppedQueues.ContainsKey(queue.Id))
                {
                    continue;
                }

                int runningInQueue = _activeExecutions.Values.Count(a => a.QueueId == queue.Id);
                int availableSlots = queue.EffectiveMaxConcurrentDownloads - runningInQueue;
                if (availableSlots <= 0)
                {
                    continue;
                }

                var candidates = jobs
                    .Where(j => j.QueueId == queue.Id && j.Status == DownloadStatus.Queued && !_activeExecutions.ContainsKey(j.Id))
                    .OrderBy(j => j.SortOrder)
                    .ThenBy(j => j.CreatedUtc)
                    .Take(availableSlots)
                    .ToList();

                foreach (var job in candidates)
                {
                    var active = new ActiveExecution(job.QueueId);
                    if (!_activeExecutions.TryAdd(job.Id, active))
                    {
                        active.Cts.Dispose();
                        continue;
                    }

                    active.Task = Task.Run(() => RunJobAsync(job, settings, active), CancellationToken.None);
                }
            }
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    private async Task RunJobAsync(DownloadJob job, AppSettings settings, ActiveExecution active)
    {
        try
        {
            var current = job with
            {
                Status = DownloadStatus.Probing,
                ErrorCode = null,
                ErrorMessage = null,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            await _store.UpdateDownloadAsync(current, CancellationToken.None).ConfigureAwait(false);
            JobUpdated?.Invoke(this, current);

            var existingSegments = await _store.GetSegmentsAsync(job.Id, CancellationToken.None).ConfigureAwait(false);
            bool canResume = existingSegments.Count > 0 && File.Exists(job.TempFilePath) && job.ToKnownMetadata() is not null;

            var request = new DownloadRequest
            {
                Id = job.Id,
                Url = job.Url,
                DestinationPath = job.DestinationPath,
                TempFilePath = job.TempFilePath,
                Headers = job.Headers.Count > 0 ? job.Headers : null,
                Proxy = job.Proxy,
                MaxConnections = job.MaxConnections,
                InitialConnections = Math.Min(settings.DefaultInitialConnections, job.MaxConnections),
                MinSplitSizeBytes = _engineOverrides?.MinSplitSizeBytes ?? settings.MinSplitSizeBytes,
                PerDownloadRateLimitBytesPerSecond = job.PerDownloadRateLimitBytesPerSecond,
                StallTimeout = _engineOverrides?.StallTimeout ?? TimeSpan.FromSeconds(8),
                AdaptiveEvaluationInterval = _engineOverrides?.AdaptiveEvaluationInterval ?? TimeSpan.FromSeconds(2),
                InitialBackoff = _engineOverrides?.InitialBackoff ?? TimeSpan.FromMilliseconds(250),
                MaxBackoff = _engineOverrides?.MaxBackoff ?? TimeSpan.FromSeconds(15),
                MaxRetriesPerSegment = _engineOverrides?.MaxRetriesPerSegment ?? 8,
                ResumeSegments = canResume ? existingSegments : null,
                KnownMetadata = canResume ? job.ToKnownMetadata() : null,
                OnCheckpointAsync = async (segments, metadata, ct) =>
                {
                    await _store.SaveSegmentsAsync(job.Id, segments, CancellationToken.None).ConfigureAwait(false);
                    long downloaded = segments.Sum(s => s.Downloaded);
                    current = current with
                    {
                        FinalUrl = metadata?.FinalUrl ?? current.FinalUrl,
                        TotalBytes = metadata?.TotalLength ?? current.TotalBytes,
                        SupportsRange = metadata?.SupportsRange ?? current.SupportsRange,
                        ETag = metadata?.ETag ?? current.ETag,
                        LastModified = metadata?.LastModified ?? current.LastModified,
                        ContentType = metadata?.ContentType ?? current.ContentType,
                        DownloadedBytes = downloaded,
                        UpdatedUtc = DateTimeOffset.UtcNow
                    };
                    await _store.UpdateDownloadAsync(current, CancellationToken.None).ConfigureAwait(false);
                }
            };

            var progress = new Progress<DownloadProgressSnapshot>(snap =>
            {
                _liveSpeeds[job.Id] = snap.BytesPerSecond;
                if (snap.State == DownloadEngineState.Downloading && current.Status != DownloadStatus.Downloading)
                {
                    current = current with { Status = DownloadStatus.Downloading, TotalBytes = snap.TotalBytes ?? current.TotalBytes, UpdatedUtc = DateTimeOffset.UtcNow };
                    JobUpdated?.Invoke(this, current);
                }

                ProgressUpdated?.Invoke(this, snap);
                RaiseAggregateSpeed();
            });

            var result = await _engine.DownloadAsync(request, progress, active.Cts.Token).ConfigureAwait(false);

            if (result.FinalSegments.Count > 0)
            {
                await _store.SaveSegmentsAsync(job.Id, result.FinalSegments, CancellationToken.None).ConfigureAwait(false);
            }

            if (result.Succeeded)
            {
                current = current with
                {
                    FinalUrl = result.Metadata?.FinalUrl ?? current.FinalUrl,
                    TotalBytes = result.Metadata?.TotalLength ?? result.BytesWritten,
                    DownloadedBytes = result.BytesWritten,
                    SupportsRange = result.Metadata?.SupportsRange ?? current.SupportsRange,
                    ETag = result.Metadata?.ETag ?? current.ETag,
                    LastModified = result.Metadata?.LastModified ?? current.LastModified,
                    ContentType = result.Metadata?.ContentType ?? current.ContentType,
                    Status = DownloadStatus.Completed,
                    ErrorCode = null,
                    ErrorMessage = null,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    CompletedUtc = DateTimeOffset.UtcNow
                };
            }
            else if (result.ErrorCode == DownloadErrorCodes.Canceled || active.UserPaused || _isShuttingDown)
            {
                current = current with
                {
                    FinalUrl = result.Metadata?.FinalUrl ?? current.FinalUrl,
                    TotalBytes = result.Metadata?.TotalLength ?? current.TotalBytes,
                    DownloadedBytes = result.BytesWritten,
                    SupportsRange = result.Metadata?.SupportsRange ?? current.SupportsRange,
                    ETag = result.Metadata?.ETag ?? current.ETag,
                    LastModified = result.Metadata?.LastModified ?? current.LastModified,
                    ContentType = result.Metadata?.ContentType ?? current.ContentType,
                    Status = active.UserCanceled ? DownloadStatus.Canceled : DownloadStatus.Paused,
                    ErrorCode = null,
                    ErrorMessage = null,
                    UpdatedUtc = DateTimeOffset.UtcNow
                };
            }
            else
            {
                current = current with
                {
                    FinalUrl = result.Metadata?.FinalUrl ?? current.FinalUrl,
                    TotalBytes = result.Metadata?.TotalLength ?? current.TotalBytes,
                    DownloadedBytes = result.BytesWritten,
                    SupportsRange = result.Metadata?.SupportsRange ?? current.SupportsRange,
                    ETag = result.Metadata?.ETag ?? current.ETag,
                    LastModified = result.Metadata?.LastModified ?? current.LastModified,
                    ContentType = result.Metadata?.ContentType ?? current.ContentType,
                    Status = DownloadStatus.Failed,
                    ErrorCode = result.ErrorCode,
                    ErrorMessage = result.ErrorMessage,
                    UpdatedUtc = DateTimeOffset.UtcNow
                };
            }

            if (!active.UserCanceled)
            {
                await _store.UpdateDownloadAsync(current, CancellationToken.None).ConfigureAwait(false);
                JobUpdated?.Invoke(this, current);
            }
        }
        catch (Exception ex)
        {
            if (!active.UserCanceled)
            {
                var failed = job with
                {
                    Status = DownloadStatus.Failed,
                    ErrorCode = DownloadErrorCodes.HttpError,
                    ErrorMessage = ex.Message,
                    UpdatedUtc = DateTimeOffset.UtcNow
                };
                try
                {
                    await _store.UpdateDownloadAsync(failed, CancellationToken.None).ConfigureAwait(false);
                    JobUpdated?.Invoke(this, failed);
                }
                catch
                {
                }
            }
        }
        finally
        {
            _liveSpeeds.TryRemove(job.Id, out _);
            _activeExecutions.TryRemove(job.Id, out _);
            active.Cts.Dispose();
            RaiseAggregateSpeed();

            if (!_isShuttingDown)
            {
                _ = Task.Run(() => DispatchQueuesAsync(CancellationToken.None));
            }
        }
    }

    private void RaiseAggregateSpeed()
    {
        double sum = 0;
        foreach (double speed in _liveSpeeds.Values)
        {
            sum += speed;
        }

        AggregateSpeedUpdated?.Invoke(this, sum);
    }

    private static string DetermineFileName(Uri url, string? overrideName)
    {
        string raw = !string.IsNullOrWhiteSpace(overrideName)
            ? overrideName.Trim()
            : Path.GetFileName(Uri.UnescapeDataString(url.AbsolutePath));

        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = "download.bin";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new(raw.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "download.bin" : cleaned;
    }

    private static DownloadCategory ResolveCategory(Guid? explicitId, string fileName, IReadOnlyList<DownloadCategory> categories)
    {
        if (explicitId.HasValue)
        {
            var match = categories.FirstOrDefault(c => c.Id == explicitId.Value);
            if (match is not null)
            {
                return match;
            }
        }

        foreach (var cat in categories.Where(c => !c.IsDefault))
        {
            foreach (string ext in cat.Extensions)
            {
                if (!string.IsNullOrWhiteSpace(ext) && fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    return cat;
                }
            }
        }

        return categories.FirstOrDefault(c => c.IsDefault) ?? categories[0];
    }

    private static DownloadQueue ResolveQueue(Guid? explicitId, IReadOnlyList<DownloadQueue> queues)
    {
        if (explicitId.HasValue)
        {
            var match = queues.FirstOrDefault(q => q.Id == explicitId.Value);
            if (match is not null)
            {
                return match;
            }
        }

        return queues.FirstOrDefault(q => q.IsDefault) ?? queues[0];
    }

    private static string EnsureUniqueDestinationPath(string directory, string fileName, IEnumerable<string> reservedPaths)
    {
        Directory.CreateDirectory(directory);
        var reservedSet = new HashSet<string>(reservedPaths, StringComparer.OrdinalIgnoreCase);

        string candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate) && !reservedSet.Contains(candidate))
        {
            return candidate;
        }

        string baseName = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{baseName} ({i}){ext}");
            if (!File.Exists(candidate) && !reservedSet.Contains(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{baseName}_{Guid.NewGuid():N}{ext}");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    public async Task ShutdownAsync()
    {
        _isShuttingDown = true;
        await Scheduler.StopAsync().ConfigureAwait(false);

        var snapshot = _activeExecutions.Values.ToList();
        foreach (var active in snapshot)
        {
            try
            {
                await active.Cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var tasks = snapshot.Select(a => a.Task).Where(t => t is not null).Cast<Task>().ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        await Scheduler.DisposeAsync().ConfigureAwait(false);
        _dispatchGate.Dispose();
    }

    private sealed class ActiveExecution(Guid queueId)
    {
        public Guid QueueId { get; } = queueId;
        public CancellationTokenSource Cts { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public bool UserPaused { get; set; }
        public bool UserCanceled { get; set; }
    }
}
