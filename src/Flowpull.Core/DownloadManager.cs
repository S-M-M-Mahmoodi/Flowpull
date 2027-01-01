using System.Collections.Concurrent;
using System.Net;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Core.Proxy;
using Flowpull.Core.Scheduling;
using Flowpull.Core.Security;
using Flowpull.Core.Verification;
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
/// Context presented to the host UI when an active or resuming download needs a refreshed URL.
/// </summary>
public sealed record LinkRefreshRequest(
    Guid DownloadId,
    string FileName,
    Uri CurrentUrl,
    int HttpStatusCode,
    long DownloadedBytes,
    long? TotalBytes);

/// <summary>
/// High-level orchestrator tying together SQLite WAL persistence, queue concurrency,
/// scheduling, domain auto-proxy rules, rate limiting, and <see cref="DownloadEngine"/>.
/// </summary>
public sealed class DownloadManager : IDownloadQueueController, IAsyncDisposable
{
    private readonly FlowpullDbStore _store;
    private readonly DownloadEngine _engine;
    private readonly TimeProvider _timeProvider;
    private readonly DownloadEngineOptions? _engineOverrides;
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);

    private readonly ConcurrentDictionary<Guid, ActiveExecution> _activeExecutions = new();
    private readonly ConcurrentDictionary<Guid, double> _liveSpeeds = new();

    private int _nextSortOrder;
    private bool _isShuttingDown;

    public DownloadManager(
        FlowpullDbStore store,
        TimeProvider? timeProvider = null,
        DownloadEngineOptions? engineOverrides = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _engineOverrides = engineOverrides;
        GlobalRateLimiter = new ByteRateLimiter(0);
        _engine = new DownloadEngine(GlobalRateLimiter);
        Scheduler = new QueueScheduler(_store, this, _timeProvider);
    }

    public FlowpullDbStore Store => _store;
    public DownloadEngine Engine => _engine;
    public ByteRateLimiter GlobalRateLimiter { get; }
    public QueueScheduler Scheduler { get; }

    public event EventHandler<DownloadJob>? JobAdded;
    public event EventHandler<DownloadJob>? JobUpdated;
    public event EventHandler<Guid>? JobRemoved;
    public event EventHandler<DownloadProgressSnapshot>? ProgressUpdated;
    public event EventHandler<double>? AggregateSpeedUpdated;

    /// <summary>
    /// Optional interactive handler invoked when a signed/temporary link expires (403/410) during transfer.
    /// </summary>
    public Func<LinkRefreshRequest, CancellationToken, ValueTask<LinkRefreshResult?>>? LinkRefreshHandler { get; set; }

    /// <summary>
    /// Optional interactive handler invoked when a server responds with an HTTP authentication challenge (401).
    /// </summary>
    public Func<CredentialsRequestContext, CancellationToken, ValueTask<CredentialsPromptResult?>>? SiteCredentialsHandler { get; set; }

    public async Task InitializeAsync(
        bool? autoResumeInterrupted = null,
        bool startScheduler = true,
        CancellationToken cancellationToken = default)
    {
        await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var settings = await _store.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        GlobalRateLimiter.UpdateLimit(settings.GlobalRateLimitBytesPerSecond);

        bool shouldAutoResume = autoResumeInterrupted ?? settings.AutoResumeInterruptedOnStartup;
        await _store.RecoverInterruptedDownloadsAsync(shouldAutoResume, cancellationToken).ConfigureAwait(false);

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

        string? canonicalExpectedChecksum = null;
        ChecksumStatus initialChecksumStatus = ChecksumStatus.None;
        if (!string.IsNullOrWhiteSpace(options.ExpectedChecksum))
        {
            if (!ChecksumVerifier.TryParseExpectedChecksum(options.ExpectedChecksum, out _, out string canonical, out _, out string? checksumErr))
            {
                throw new ArgumentException(checksumErr ?? "Invalid expected checksum.", nameof(options));
            }

            canonicalExpectedChecksum = canonical;
            initialChecksumStatus = ChecksumStatus.Pending;
        }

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
            SortOrder: Interlocked.Increment(ref _nextSortOrder),
            PauseReason: PauseReason.None,
            FileNameUserSpecified: !string.IsNullOrWhiteSpace(options.FileName),
            ExpectedChecksum: canonicalExpectedChecksum,
            ComputedChecksum: null,
            ChecksumStatus: initialChecksumStatus,
            WarningMessage: null);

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

        var queue = await _store.GetQueueAsync(job.QueueId, cancellationToken).ConfigureAwait(false);
        if (queue is not null && queue.IsManuallyStopped)
        {
            await _store.UpsertQueueAsync(queue with { IsManuallyStopped = false }, cancellationToken).ConfigureAwait(false);
        }

        var updated = job with
        {
            Status = DownloadStatus.Queued,
            PauseReason = PauseReason.None,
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

    public async Task RestartDownloadAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        if (_activeExecutions.TryGetValue(downloadId, out var active))
        {
            active.UserPaused = true;
            active.PauseReason = PauseReason.User;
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
        if (job is null)
        {
            return;
        }

        TryDeleteFile(job.TempFilePath);
        await _store.SaveSegmentsAsync(downloadId, [], cancellationToken).ConfigureAwait(false);

        var queue = await _store.GetQueueAsync(job.QueueId, cancellationToken).ConfigureAwait(false);
        if (queue is not null && queue.IsManuallyStopped)
        {
            await _store.UpsertQueueAsync(queue with { IsManuallyStopped = false }, cancellationToken).ConfigureAwait(false);
        }

        var reset = job with
        {
            FinalUrl = null,
            Status = DownloadStatus.Queued,
            PauseReason = PauseReason.None,
            TotalBytes = null,
            DownloadedBytes = 0,
            SupportsRange = false,
            ETag = null,
            LastModified = null,
            ContentType = null,
            ErrorCode = null,
            ErrorMessage = null,
            CompletedUtc = null,
            UpdatedUtc = DateTimeOffset.UtcNow,
            ComputedChecksum = null,
            ChecksumStatus = string.IsNullOrWhiteSpace(job.ExpectedChecksum) ? ChecksumStatus.None : ChecksumStatus.Pending,
            WarningMessage = null
        };

        await _store.UpdateDownloadAsync(reset, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, reset);
        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshDownloadLinkAsync(
        Guid downloadId,
        Uri newUrl,
        IReadOnlyDictionary<string, string>? updatedHeaders = null,
        bool autoResume = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newUrl);
        if (newUrl.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Refreshed URL must use http:// or https://.", nameof(newUrl));
        }

        if (_activeExecutions.TryGetValue(downloadId, out var active))
        {
            active.UserPaused = true;
            active.PauseReason = PauseReason.User;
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
        if (job is null)
        {
            return;
        }

        var mergedHeaders = new Dictionary<string, string>(job.Headers, StringComparer.OrdinalIgnoreCase);
        if (updatedHeaders is not null)
        {
            foreach (var (k, v) in updatedHeaders)
            {
                if (string.IsNullOrWhiteSpace(k))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(v))
                {
                    mergedHeaders.Remove(k);
                }
                else
                {
                    mergedHeaders[k] = v;
                }
            }
        }

        var refreshed = job with
        {
            Url = newUrl,
            FinalUrl = null,
            ETag = null,
            LastModified = null,
            Headers = mergedHeaders,
            ErrorCode = null,
            ErrorMessage = null,
            WarningMessage = null,
            Status = autoResume ? DownloadStatus.Queued : DownloadStatus.Paused,
            PauseReason = autoResume ? PauseReason.None : PauseReason.User,
            UpdatedUtc = DateTimeOffset.UtcNow
        };

        await _store.UpdateDownloadAsync(refreshed, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, refreshed);

        if (autoResume)
        {
            var queue = await _store.GetQueueAsync(job.QueueId, cancellationToken).ConfigureAwait(false);
            if (queue is not null && queue.IsManuallyStopped)
            {
                await _store.UpsertQueueAsync(queue with { IsManuallyStopped = false }, cancellationToken).ConfigureAwait(false);
            }

            await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SiteLogin?> FindMatchingSiteLoginAsync(Uri url, CancellationToken cancellationToken = default)
    {
        var logins = await _store.GetAllSiteLoginsAsync(cancellationToken).ConfigureAwait(false);
        return SiteLoginMatcher.FindBestMatch(url, logins);
    }

    public async Task UpdateExpectedChecksumAsync(
        Guid downloadId,
        string? expectedChecksum,
        CancellationToken cancellationToken = default)
    {
        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        string? canonical = null;
        ChecksumStatus status = ChecksumStatus.None;
        if (!string.IsNullOrWhiteSpace(expectedChecksum))
        {
            if (!ChecksumVerifier.TryParseExpectedChecksum(expectedChecksum, out _, out string parsedCanonical, out _, out string? error))
            {
                throw new ArgumentException(error ?? "Invalid checksum format.", nameof(expectedChecksum));
            }

            canonical = parsedCanonical;
            status = ChecksumStatus.Pending;
        }

        var updated = job with
        {
            ExpectedChecksum = canonical,
            ComputedChecksum = canonical is null ? null : job.ComputedChecksum,
            ChecksumStatus = status,
            UpdatedUtc = DateTimeOffset.UtcNow
        };

        await _store.UpdateDownloadAsync(updated, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, updated);
    }

    public async Task<ChecksumVerificationResult> VerifyDownloadChecksumAsync(
        Guid downloadId,
        string? expectedChecksumOverride = null,
        CancellationToken cancellationToken = default)
    {
        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return new ChecksumVerificationResult(ChecksumStatus.Error, ChecksumAlgorithm.None, expectedChecksumOverride, null, "Download job not found.");
        }

        string? rawExpected = !string.IsNullOrWhiteSpace(expectedChecksumOverride)
            ? expectedChecksumOverride
            : job.ExpectedChecksum;

        if (string.IsNullOrWhiteSpace(rawExpected))
        {
            return new ChecksumVerificationResult(ChecksumStatus.Error, ChecksumAlgorithm.None, null, null, "No expected checksum provided.");
        }

        if (!ChecksumVerifier.TryParseExpectedChecksum(rawExpected, out _, out string canonicalExpected, out _, out string? parseError))
        {
            return new ChecksumVerificationResult(ChecksumStatus.Error, ChecksumAlgorithm.None, rawExpected, null, parseError);
        }

        var verifyingJob = job with
        {
            ExpectedChecksum = canonicalExpected,
            ChecksumStatus = ChecksumStatus.Verifying,
            UpdatedUtc = DateTimeOffset.UtcNow
        };
        await _store.UpdateDownloadAsync(verifyingJob, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, verifyingJob);

        var verification = await ChecksumVerifier.VerifyFileAsync(job.DestinationPath, canonicalExpected, cancellationToken)
            .ConfigureAwait(false);

        var latest = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false) ?? verifyingJob;
        var completedJob = latest with
        {
            ExpectedChecksum = canonicalExpected,
            ComputedChecksum = verification.ComputedChecksum ?? latest.ComputedChecksum,
            ChecksumStatus = verification.Status,
            UpdatedUtc = DateTimeOffset.UtcNow
        };
        await _store.UpdateDownloadAsync(completedJob, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, completedJob);

        return verification;
    }

    public async Task MoveDownloadToQueueAsync(Guid downloadId, Guid targetQueueId, CancellationToken cancellationToken = default)
    {
        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        var targetQueue = await _store.GetQueueAsync(targetQueueId, cancellationToken).ConfigureAwait(false);
        if (job is null || targetQueue is null || job.QueueId == targetQueueId)
        {
            return;
        }

        if (_activeExecutions.TryGetValue(downloadId, out var active))
        {
            active.QueueId = targetQueueId;
        }

        var updated = job with { QueueId = targetQueueId, UpdatedUtc = DateTimeOffset.UtcNow };
        await _store.UpdateDownloadAsync(updated, cancellationToken).ConfigureAwait(false);
        JobUpdated?.Invoke(this, updated);
        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteQueueAsync(Guid queueId, CancellationToken cancellationToken = default)
    {
        await _store.DeleteQueueAsync(queueId, cancellationToken).ConfigureAwait(false);
        var defaultQueue = (await _store.GetAllQueuesAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(q => q.IsDefault);

        if (defaultQueue is not null)
        {
            foreach (var active in _activeExecutions.Values.Where(a => a.QueueId == queueId))
            {
                active.QueueId = defaultQueue.Id;
            }

            var reassigned = (await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false))
                .Where(j => j.QueueId == defaultQueue.Id);
            foreach (var job in reassigned)
            {
                JobUpdated?.Invoke(this, job);
            }
        }

        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task PauseAsync(Guid downloadId, CancellationToken cancellationToken = default) =>
        PauseAsync(downloadId, PauseReason.User, cancellationToken);

    public async Task PauseAsync(Guid downloadId, PauseReason reason, CancellationToken cancellationToken = default)
    {
        if (_activeExecutions.TryGetValue(downloadId, out var active))
        {
            active.UserPaused = true;
            active.PauseReason = reason;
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
            var paused = job with
            {
                Status = DownloadStatus.Paused,
                PauseReason = reason,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            await _store.UpdateDownloadAsync(paused, cancellationToken).ConfigureAwait(false);
            JobUpdated?.Invoke(this, paused);
        }
    }

    public async Task PauseAllAsync(CancellationToken cancellationToken = default)
    {
        var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.Status is DownloadStatus.Queued or DownloadStatus.Probing or DownloadStatus.Downloading))
        {
            await PauseAsync(job.Id, PauseReason.User, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ResumeAllAsync(CancellationToken cancellationToken = default)
    {
        var queues = await _store.GetAllQueuesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var q in queues.Where(q => q.IsManuallyStopped))
        {
            await _store.UpsertQueueAsync(q with { IsManuallyStopped = false }, cancellationToken).ConfigureAwait(false);
        }

        var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.Status == DownloadStatus.Paused))
        {
            var updated = job with
            {
                Status = DownloadStatus.Queued,
                PauseReason = PauseReason.None,
                ErrorCode = null,
                ErrorMessage = null,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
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

    public async Task StartQueueAsync(Guid queueId, bool triggeredBySchedule = false, CancellationToken cancellationToken = default)
    {
        var queue = await _store.GetQueueAsync(queueId, cancellationToken).ConfigureAwait(false);
        if (queue is null)
        {
            return;
        }

        if (triggeredBySchedule)
        {
            if (queue.IsManuallyStopped)
            {
                return;
            }
        }
        else if (queue.IsManuallyStopped)
        {
            await _store.UpsertQueueAsync(queue with { IsManuallyStopped = false }, cancellationToken).ConfigureAwait(false);
        }

        var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.QueueId == queueId && j.Status == DownloadStatus.Paused))
        {
            // When triggered by schedule, never override downloads paused manually by the user.
            if (triggeredBySchedule && job.PauseReason != PauseReason.Schedule)
            {
                continue;
            }

            var queued = job with
            {
                Status = DownloadStatus.Queued,
                PauseReason = PauseReason.None,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            await _store.UpdateDownloadAsync(queued, cancellationToken).ConfigureAwait(false);
            JobUpdated?.Invoke(this, queued);
        }

        await DispatchQueuesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopQueueAsync(Guid queueId, bool triggeredBySchedule = false, CancellationToken cancellationToken = default)
    {
        var queue = await _store.GetQueueAsync(queueId, cancellationToken).ConfigureAwait(false);
        if (queue is not null && !triggeredBySchedule && !queue.IsManuallyStopped)
        {
            await _store.UpsertQueueAsync(queue with { IsManuallyStopped = true }, cancellationToken).ConfigureAwait(false);
        }

        var pauseReason = triggeredBySchedule ? PauseReason.Schedule : PauseReason.User;
        var jobs = await _store.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in jobs.Where(j => j.QueueId == queueId && j.Status is DownloadStatus.Probing or DownloadStatus.Downloading))
        {
            await PauseAsync(job.Id, pauseReason, cancellationToken).ConfigureAwait(false);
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
        long normalized = Math.Max(0, bytesPerSecond);
        if (_activeExecutions.TryGetValue(downloadId, out var active))
        {
            active.PerDownloadLimiter.UpdateLimit(normalized);
        }

        var job = await _store.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        var updated = job with { PerDownloadRateLimitBytesPerSecond = normalized, UpdatedUtc = DateTimeOffset.UtcNow };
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

            DateTimeOffset localNow = _timeProvider.GetLocalNow();

            foreach (var queue in queues)
            {
                if (queue.IsManuallyStopped)
                {
                    continue;
                }

                if (queue.ScheduleEnabled && !QueueScheduler.IsWindowActive(queue, localNow))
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
                    var active = new ActiveExecution(job.QueueId, job.PerDownloadRateLimitBytesPerSecond);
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
            object stateGate = new();
            var current = job with
            {
                Status = DownloadStatus.Probing,
                PauseReason = PauseReason.None,
                ErrorCode = null,
                ErrorMessage = null,
                UpdatedUtc = DateTimeOffset.UtcNow
            };

            DownloadJob UpdateCurrent(Func<DownloadJob, DownloadJob> updater)
            {
                lock (stateGate)
                {
                    current = updater(current);
                    return current;
                }
            }

            await _store.UpdateDownloadAsync(current, CancellationToken.None).ConfigureAwait(false);
            JobUpdated?.Invoke(this, current);

            var existingSegments = await _store.GetSegmentsAsync(job.Id, CancellationToken.None).ConfigureAwait(false);
            bool canResume = existingSegments.Count > 0 && File.Exists(job.TempFilePath) && job.ToKnownMetadata() is not null;

            NetworkCredential? initialCredentials = null;
            if (!job.Headers.ContainsKey("Authorization"))
            {
                var matchingLogin = await FindMatchingSiteLoginAsync(job.Url, CancellationToken.None).ConfigureAwait(false);
                if (matchingLogin is not null)
                {
                    initialCredentials = new NetworkCredential(matchingLogin.Username, matchingLogin.Password);
                }
            }

            var request = new DownloadRequest
            {
                Id = job.Id,
                Url = job.Url,
                DestinationPath = job.DestinationPath,
                TempFilePath = job.TempFilePath,
                Headers = job.Headers.Count > 0 ? job.Headers : null,
                Credentials = initialCredentials,
                Proxy = job.Proxy,
                MaxConnections = job.MaxConnections,
                InitialConnections = Math.Min(settings.DefaultInitialConnections, job.MaxConnections),
                MinSplitSizeBytes = _engineOverrides?.MinSplitSizeBytes ?? settings.MinSplitSizeBytes,
                PerDownloadRateLimitBytesPerSecond = job.PerDownloadRateLimitBytesPerSecond,
                PerDownloadRateLimiter = active.PerDownloadLimiter,
                StallTimeout = _engineOverrides?.StallTimeout ?? TimeSpan.FromSeconds(8),
                AdaptiveEvaluationInterval = _engineOverrides?.AdaptiveEvaluationInterval ?? TimeSpan.FromSeconds(2),
                InitialBackoff = _engineOverrides?.InitialBackoff ?? TimeSpan.FromMilliseconds(250),
                MaxBackoff = _engineOverrides?.MaxBackoff ?? TimeSpan.FromSeconds(15),
                MaxRetriesPerSegment = _engineOverrides?.MaxRetriesPerSegment ?? 8,
                ResumeSegments = canResume ? existingSegments : null,
                KnownMetadata = canResume ? job.ToKnownMetadata() : null,
                OnLinkRefreshRequestedAsync = LinkRefreshHandler is null
                    ? null
                    : async (ctx, ct) =>
                    {
                        DownloadJob snap;
                        lock (stateGate)
                        {
                            snap = current;
                        }

                        var req = new LinkRefreshRequest(
                            ctx.DownloadId,
                            snap.FileName,
                            ctx.CurrentUrl,
                            ctx.HttpStatusCode,
                            snap.DownloadedBytes,
                            snap.TotalBytes);

                        var refreshed = await LinkRefreshHandler(req, ct).ConfigureAwait(false);
                        if (refreshed is not null)
                        {
                            var updated = UpdateCurrent(c =>
                            {
                                var merged = new Dictionary<string, string>(c.Headers, StringComparer.OrdinalIgnoreCase);
                                if (refreshed.Headers is not null)
                                {
                                    foreach (var (k, v) in refreshed.Headers)
                                    {
                                        if (!string.IsNullOrWhiteSpace(k))
                                        {
                                            merged[k] = v;
                                        }
                                    }
                                }

                                return c with
                                {
                                    Url = refreshed.Url,
                                    FinalUrl = null,
                                    ETag = null,
                                    LastModified = null,
                                    Headers = merged,
                                    WarningMessage = null,
                                    UpdatedUtc = DateTimeOffset.UtcNow
                                };
                            });

                            await _store.UpdateDownloadAsync(updated, CancellationToken.None).ConfigureAwait(false);
                            JobUpdated?.Invoke(this, updated);
                        }

                        return refreshed;
                    },
                OnCredentialsRequestedAsync = SiteCredentialsHandler is null
                    ? null
                    : async (ctx, ct) =>
                    {
                        var creds = await SiteCredentialsHandler(ctx, ct).ConfigureAwait(false);
                        if (creds is not null)
                        {
                            if (creds.SaveForSite)
                            {
                                string hostPattern = ctx.Url.Host;
                                var existingLogins = await _store.GetAllSiteLoginsAsync(CancellationToken.None).ConfigureAwait(false);
                                var match = existingLogins.FirstOrDefault(l =>
                                    string.Equals(l.HostPattern, hostPattern, StringComparison.OrdinalIgnoreCase));
                                var loginToSave = new SiteLogin(
                                    match?.Id ?? Guid.NewGuid(),
                                    match?.Name ?? hostPattern,
                                    hostPattern,
                                    creds.Username,
                                    creds.Password,
                                    IsEnabled: true,
                                    match?.CreatedUtc ?? DateTimeOffset.UtcNow);
                                await _store.UpsertSiteLoginAsync(loginToSave, CancellationToken.None).ConfigureAwait(false);
                            }
                            else if (!string.Equals(ctx.AuthScheme, "Digest", StringComparison.OrdinalIgnoreCase))
                            {
                                var updated = UpdateCurrent(c =>
                                {
                                    var merged = new Dictionary<string, string>(c.Headers, StringComparer.OrdinalIgnoreCase)
                                    {
                                        ["Authorization"] = SiteLoginMatcher.CreateBasicAuthorizationHeader(creds.Username, creds.Password)
                                    };
                                    return c with { Headers = merged, UpdatedUtc = DateTimeOffset.UtcNow };
                                });
                                await _store.UpdateDownloadAsync(updated, CancellationToken.None).ConfigureAwait(false);
                                JobUpdated?.Invoke(this, updated);
                            }
                        }

                        return creds;
                    },
                OnCheckpointAsync = async (segments, metadata, ct) =>
                {
                    await _store.SaveSegmentsAsync(job.Id, segments, CancellationToken.None).ConfigureAwait(false);
                    long downloaded = segments.Sum(s => s.Downloaded);
                    var snapshot = UpdateCurrent(c => c with
                    {
                        FinalUrl = metadata?.FinalUrl ?? c.FinalUrl,
                        TotalBytes = metadata?.TotalLength ?? c.TotalBytes,
                        SupportsRange = metadata?.SupportsRange ?? c.SupportsRange,
                        ETag = metadata?.ETag ?? c.ETag,
                        LastModified = metadata?.LastModified ?? c.LastModified,
                        ContentType = metadata?.ContentType ?? c.ContentType,
                        DownloadedBytes = downloaded,
                        UpdatedUtc = DateTimeOffset.UtcNow
                    });
                    await _store.UpdateDownloadAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                }
            };

            var progress = new Progress<DownloadProgressSnapshot>(snap =>
            {
                _liveSpeeds[job.Id] = snap.BytesPerSecond;
                DownloadJob? transitioned = null;
                lock (stateGate)
                {
                    if (snap.State == DownloadEngineState.Downloading && current.Status != DownloadStatus.Downloading)
                    {
                        current = current with { Status = DownloadStatus.Downloading, TotalBytes = snap.TotalBytes ?? current.TotalBytes, UpdatedUtc = DateTimeOffset.UtcNow };
                        transitioned = current;
                    }
                }

                if (transitioned is not null)
                {
                    JobUpdated?.Invoke(this, transitioned);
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
                string finalFileName = current.FileName;
                string finalDestPath = current.DestinationPath;
                string finalTempPath = current.TempFilePath;
                Guid finalCategoryId = current.CategoryId;

                string? suggested = result.Metadata?.SuggestedFileName;
                if (!current.FileNameUserSpecified &&
                    !string.IsNullOrWhiteSpace(suggested) &&
                    ShouldApplySuggestedFileName(current.FileName, suggested))
                {
                    try
                    {
                        string cleanedSuggested = DetermineFileName(job.Url, suggested);
                        string? dir = Path.GetDirectoryName(current.DestinationPath);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            var existingPaths = (await _store.GetAllDownloadsAsync(CancellationToken.None).ConfigureAwait(false))
                                .Where(j => j.Id != job.Id)
                                .Select(j => j.DestinationPath);
                            string newDest = EnsureUniqueDestinationPath(dir, cleanedSuggested, existingPaths);
                            if (File.Exists(current.DestinationPath))
                            {
                                File.Move(current.DestinationPath, newDest, overwrite: true);
                                finalDestPath = newDest;
                                finalFileName = Path.GetFileName(newDest);
                                finalTempPath = newDest + ".flowpart";

                                var categories = await _store.GetAllCategoriesAsync(CancellationToken.None).ConfigureAwait(false);
                                var currentCat = categories.FirstOrDefault(c => c.Id == current.CategoryId);
                                if (currentCat is null || currentCat.IsDefault)
                                {
                                    finalCategoryId = ResolveCategory(null, finalFileName, categories).Id;
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Keep original path if rename fails on disk.
                    }
                }

                UpdateCurrent(c => c with
                {
                    FileName = finalFileName,
                    DestinationPath = finalDestPath,
                    TempFilePath = finalTempPath,
                    CategoryId = finalCategoryId,
                    FinalUrl = result.Metadata?.FinalUrl ?? c.FinalUrl,
                    TotalBytes = result.Metadata?.TotalLength ?? result.BytesWritten,
                    DownloadedBytes = result.BytesWritten,
                    SupportsRange = result.Metadata?.SupportsRange ?? c.SupportsRange,
                    ETag = result.Metadata?.ETag ?? c.ETag,
                    LastModified = result.Metadata?.LastModified ?? c.LastModified,
                    ContentType = result.Metadata?.ContentType ?? c.ContentType,
                    Status = DownloadStatus.Completed,
                    PauseReason = PauseReason.None,
                    ErrorCode = null,
                    ErrorMessage = null,
                    WarningMessage = result.Warning,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    CompletedUtc = DateTimeOffset.UtcNow
                });
            }
            else if (result.ErrorCode == DownloadErrorCodes.Canceled || active.UserPaused || _isShuttingDown)
            {
                PauseReason pauseReason = _isShuttingDown && !active.UserPaused ? PauseReason.Interrupted : active.PauseReason;
                UpdateCurrent(c => c with
                {
                    FinalUrl = result.Metadata?.FinalUrl ?? c.FinalUrl,
                    TotalBytes = result.Metadata?.TotalLength ?? c.TotalBytes,
                    DownloadedBytes = result.BytesWritten,
                    SupportsRange = result.Metadata?.SupportsRange ?? c.SupportsRange,
                    ETag = result.Metadata?.ETag ?? c.ETag,
                    LastModified = result.Metadata?.LastModified ?? c.LastModified,
                    ContentType = result.Metadata?.ContentType ?? c.ContentType,
                    Status = active.UserCanceled ? DownloadStatus.Canceled : DownloadStatus.Paused,
                    PauseReason = active.UserCanceled ? PauseReason.None : pauseReason,
                    ErrorCode = null,
                    ErrorMessage = null,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });
            }
            else
            {
                UpdateCurrent(c => c with
                {
                    FinalUrl = result.Metadata?.FinalUrl ?? c.FinalUrl,
                    TotalBytes = result.Metadata?.TotalLength ?? c.TotalBytes,
                    DownloadedBytes = result.BytesWritten,
                    SupportsRange = result.Metadata?.SupportsRange ?? c.SupportsRange,
                    ETag = result.Metadata?.ETag ?? c.ETag,
                    LastModified = result.Metadata?.LastModified ?? c.LastModified,
                    ContentType = result.Metadata?.ContentType ?? c.ContentType,
                    Status = DownloadStatus.Failed,
                    PauseReason = PauseReason.None,
                    ErrorCode = result.ErrorCode,
                    ErrorMessage = result.ErrorMessage,
                    UpdatedUtc = DateTimeOffset.UtcNow
                });
            }

            if (!active.UserCanceled)
            {
                DownloadJob finalSnapshot;
                lock (stateGate)
                {
                    finalSnapshot = current;
                }

                await _store.UpdateDownloadAsync(finalSnapshot, CancellationToken.None).ConfigureAwait(false);
                JobUpdated?.Invoke(this, finalSnapshot);

                if (result.Succeeded && !string.IsNullOrWhiteSpace(finalSnapshot.ExpectedChecksum))
                {
                    var verifying = UpdateCurrent(c => c with
                    {
                        ChecksumStatus = ChecksumStatus.Verifying,
                        UpdatedUtc = DateTimeOffset.UtcNow
                    });
                    await _store.UpdateDownloadAsync(verifying, CancellationToken.None).ConfigureAwait(false);
                    JobUpdated?.Invoke(this, verifying);

                    var verification = await ChecksumVerifier
                        .VerifyFileAsync(verifying.DestinationPath, verifying.ExpectedChecksum!, CancellationToken.None)
                        .ConfigureAwait(false);

                    var verifiedSnapshot = UpdateCurrent(c => c with
                    {
                        ComputedChecksum = verification.ComputedChecksum ?? c.ComputedChecksum,
                        ChecksumStatus = verification.Status,
                        UpdatedUtc = DateTimeOffset.UtcNow
                    });
                    await _store.UpdateDownloadAsync(verifiedSnapshot, CancellationToken.None).ConfigureAwait(false);
                    JobUpdated?.Invoke(this, verifiedSnapshot);
                }
            }
        }
        catch (Exception ex)
        {
            if (!active.UserCanceled)
            {
                var failed = job with
                {
                    Status = DownloadStatus.Failed,
                    PauseReason = PauseReason.None,
                    ErrorCode = DownloadEngine.ClassifyExceptionErrorCode(ex),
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

    private static bool ShouldApplySuggestedFileName(string currentFileName, string suggestedFileName)
    {
        if (string.IsNullOrWhiteSpace(suggestedFileName))
        {
            return false;
        }

        bool currentHasExtension = !string.IsNullOrEmpty(Path.GetExtension(currentFileName));
        bool suggestedHasExtension = !string.IsNullOrEmpty(Path.GetExtension(suggestedFileName));
        if (string.Equals(currentFileName, "download.bin", StringComparison.OrdinalIgnoreCase))
        {
            return !string.Equals(suggestedFileName, currentFileName, StringComparison.OrdinalIgnoreCase);
        }

        return !currentHasExtension && suggestedHasExtension;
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

    private sealed class ActiveExecution(Guid queueId, long initialRateLimitBps)
    {
        public Guid QueueId { get; set; } = queueId;
        public ByteRateLimiter PerDownloadLimiter { get; } = new(initialRateLimitBps);
        public CancellationTokenSource Cts { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public bool UserPaused { get; set; }
        public PauseReason PauseReason { get; set; } = PauseReason.User;
        public bool UserCanceled { get; set; }
    }
}
