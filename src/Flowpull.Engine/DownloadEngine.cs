using System.Buffers;
using System.Diagnostics;
using System.Net;
using Flowpull.Engine.Concurrency;
using Flowpull.Engine.Http;
using Flowpull.Engine.Models;
using Flowpull.Engine.RateLimiting;
using Flowpull.Engine.Segments;
using Flowpull.Engine.Validation;
using Microsoft.Win32.SafeHandles;

namespace Flowpull.Engine;

/// <summary>
/// Pure asynchronous HTTP download engine supporting single-GET probing, dynamic
/// work-stealing segmentation, anti-corruption validation, adaptive concurrency scaling,
/// per-download proxies, and token-bucket rate limiting.
/// </summary>
public sealed class DownloadEngine
{
    private const int DefaultReadBufferSize = 65_536;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(2);

    private readonly ByteRateLimiter? _globalRateLimiter;

    public DownloadEngine(ByteRateLimiter? globalRateLimiter = null)
    {
        _globalRateLimiter = globalRateLimiter;
    }

    public async Task<DownloadResult> DownloadAsync(
        DownloadRequest request,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Url);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DestinationPath);
        request.Proxy.Validate();

        string tempPath = request.GetEffectiveTempFilePath();
        EnsureParentDirectoryExists(request.DestinationPath);
        EnsureParentDirectoryExists(tempPath);

        int maxConnections = request.GetEffectiveMaxConnections();
        int initialConnections = request.GetEffectiveInitialConnections();
        var perDownloadLimiter = request.PerDownloadRateLimiter ??
            (request.PerDownloadRateLimitBytesPerSecond > 0
                ? new ByteRateLimiter(request.PerDownloadRateLimitBytesPerSecond)
                : null);
        var limiter = new CompositeByteRateLimiter(_globalRateLimiter, perDownloadLimiter);
        var adaptive = new AdaptiveConcurrencyController(
            initialConnections,
            maxConnections,
            request.AdaptiveEvaluationInterval,
            request.InitialBackoff,
            request.MaxBackoff);

        var coordinator = new SegmentCoordinator();
        bool isResuming = request.ResumeSegments is { Count: > 0 } && request.KnownMetadata is not null;
        using var transferCtx = new ActiveTransferContext(request);

        EmitProgress(progress, request.Id, DownloadEngineState.Probing, request.KnownMetadata?.TotalLength, 0, 0, 0, adaptive.TargetConnections, [], request.KnownMetadata);

        HttpClient? probeClient = null;
        HttpResponseMessage? probeResponse = null;
        Stream? probeStream = null;
        byte[]? initialChunk = null;
        int initialChunkLength = 0;
        bool initialChunkEof = false;
        ResourceMetadata? metadata = request.KnownMetadata;
        SegmentSlot? initialSlot = null;

        string? fatalErrorCode = null;
        string? fatalErrorMessage = null;
        string? lastWarning = null;
        object errorGate = new();

        void SetFatalError(string code, string message)
        {
            lock (errorGate)
            {
                if (fatalErrorCode is null)
                {
                    fatalErrorCode = code;
                    fatalErrorMessage = message;
                }
            }
        }

        void SetWarning(string message) => Volatile.Write(ref lastWarning, message);

        try
        {
            // Phase A: Probe (single GET with Range: bytes=0-; never sends HEAD) and validate initial bytes.
            if (isResuming)
            {
                var known = request.KnownMetadata!;
                if (known.SupportsRange && known.TotalLength.HasValue)
                {
                    coordinator.InitializeFromCheckpoints(request.ResumeSegments!, known.TotalLength.Value, supportsRange: true);
                    if (coordinator.VerifyContiguousCoverage(known.TotalLength.Value))
                    {
                        // All segments already finished before pause/crash; finalize directly.
                        return await FinalizeFromCompletedTempAsync(request, tempPath, known, coordinator, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    isResuming = false;
                }
            }

            if (isResuming)
            {
                // For resume, validate the resource using the first incomplete segment so we don't re-download offset 0.
                if (!coordinator.TryAcquireOrSteal(request.MinSplitSizeBytes, out initialSlot) || initialSlot is null)
                {
                    return new DownloadResult(
                        false,
                        request.DestinationPath,
                        coordinator.GetDownloadedBytes(),
                        metadata,
                        DownloadErrorCodes.HttpError,
                        "No pending segments available to resume.",
                        coordinator.SnapshotCheckpoints());
                }

                    var probeOutcome = await ProbeForSlotAsync(
                    request,
                    transferCtx,
                    initialSlot.Position,
                    initialSlot.End >= 0 ? initialSlot.End : null,
                    request.KnownMetadata,
                    adaptive,
                    SetWarning,
                    cancellationToken).ConfigureAwait(false);

                if (!probeOutcome.Succeeded)
                {
                    coordinator.ReleaseSegment(initialSlot, completed: false);
                    await SafeCheckpointAsync(request, coordinator, metadata, CancellationToken.None).ConfigureAwait(false);
                    return new DownloadResult(
                        false,
                        request.DestinationPath,
                        coordinator.GetDownloadedBytes(),
                        metadata,
                        probeOutcome.ErrorCode,
                        probeOutcome.ErrorMessage,
                        coordinator.SnapshotCheckpoints());
                }

                probeClient = probeOutcome.Client;
                probeResponse = probeOutcome.Response;
                probeStream = probeOutcome.Stream;
                initialChunk = probeOutcome.InitialChunk;
                initialChunkLength = probeOutcome.InitialChunkLength;
                initialChunkEof = probeOutcome.InitialChunkEof;
                metadata = probeOutcome.Metadata;
            }
            else
            {
                var probeOutcome = await ProbeForSlotAsync(
                    request,
                    transferCtx,
                    rangeStart: 0,
                    rangeEnd: null,
                    baseline: null,
                    adaptive,
                    SetWarning,
                    cancellationToken).ConfigureAwait(false);

                if (!probeOutcome.Succeeded)
                {
                    return new DownloadResult(
                        false,
                        request.DestinationPath,
                        0,
                        probeOutcome.Metadata,
                        probeOutcome.ErrorCode,
                        probeOutcome.ErrorMessage,
                        []);
                }

                probeClient = probeOutcome.Client;
                probeResponse = probeOutcome.Response;
                probeStream = probeOutcome.Stream;
                initialChunk = probeOutcome.InitialChunk;
                initialChunkLength = probeOutcome.InitialChunkLength;
                initialChunkEof = probeOutcome.InitialChunkEof;
                metadata = probeOutcome.Metadata!;

                if (metadata.SupportsRange && metadata.TotalLength.HasValue)
                {
                    initialSlot = coordinator.InitializeFresh(metadata.TotalLength.Value);
                }
                else
                {
                    initialSlot = coordinator.InitializeUnknownLength(metadata.TotalLength, supportsRange: false);
                }
            }

            // Handle empty 0-byte resource immediately.
            if (metadata!.TotalLength == 0)
            {
                await File.WriteAllBytesAsync(tempPath, [], cancellationToken).ConfigureAwait(false);
                DisposeProbeResources(ref probeStream, ref probeResponse, ref probeClient, ref initialChunk);
                File.Move(tempPath, request.DestinationPath, overwrite: true);
                var cps = coordinator.SnapshotCheckpoints();
                await SafeCheckpointAsync(request, coordinator, metadata, CancellationToken.None).ConfigureAwait(false);
                EmitProgress(progress, request.Id, DownloadEngineState.Completed, 0, 0, 0, 0, 0, cps, metadata, Volatile.Read(ref lastWarning));
                return new DownloadResult(true, request.DestinationPath, 0, metadata, null, null, cps, Volatile.Read(ref lastWarning));
            }

            // Phase B: Open .flowpart handle and run worker #0 + adaptive work-stealing pool.
            using SafeFileHandle fileHandle = File.OpenHandle(
                tempPath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.ReadWrite,
                FileOptions.Asynchronous | FileOptions.RandomAccess);

            if (!isResuming && metadata.TotalLength.HasValue)
            {
                RandomAccess.SetLength(fileHandle, metadata.TotalLength.Value);
            }

            using var internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var activeWorkersLock = new Lock();
            var workerTasks = new List<Task>();
            int activeWorkerCount = 0;
            bool canSpawnMultiple = metadata.SupportsRange && metadata.TotalLength.HasValue && metadata.TotalLength.Value > request.MinSplitSizeBytes;
            int effectiveMaxWorkers = canSpawnMultiple ? maxConnections : 1;

            // Start worker #0 reusing the already-open probe response stream (zero wasted round-trip!).
            Interlocked.Increment(ref activeWorkerCount);
            Task worker0 = Task.Run(async () =>
            {
                try
                {
                    await RunProbeWorkerAsync(
                        workerId: 0,
                        request,
                        transferCtx,
                        fileHandle,
                        metadata,
                        coordinator,
                        adaptive,
                        limiter,
                        initialSlot!,
                        probeClient!,
                        probeResponse!,
                        probeStream!,
                        initialChunk!,
                        initialChunkLength,
                        initialChunkEof,
                        canSpawnMultiple,
                        () => Volatile.Read(ref activeWorkerCount),
                        SetFatalError,
                        SetWarning,
                        internalCts).ConfigureAwait(false);
                }
                finally
                {
                    probeClient = null;
                    probeResponse = null;
                    probeStream = null;
                    initialChunk = null;
                    Interlocked.Decrement(ref activeWorkerCount);
                }
            }, CancellationToken.None);

            lock (activeWorkersLock)
            {
                workerTasks.Add(worker0);
            }

            int nextWorkerId = 1;
            long lastSampleBytes = coordinator.GetDownloadedBytes();
            long lastSampleTimestamp = Stopwatch.GetTimestamp();
            double smoothedBps = 0;
            var lastCheckpointAt = DateTimeOffset.UtcNow;

            // Coordinator loop: spawn workers up to adaptive target, sample speed, emit progress & checkpoints.
            while (true)
            {
                if (canSpawnMultiple && !internalCts.IsCancellationRequested && fatalErrorCode is null)
                {
                    int target = Math.Min(adaptive.TargetConnections, effectiveMaxWorkers);
                    while (Volatile.Read(ref activeWorkerCount) < target && coordinator.HasPendingOrActiveWork())
                    {
                        if (!coordinator.TryAcquireOrSteal(request.MinSplitSizeBytes, out var stolenSlot) || stolenSlot is null)
                        {
                            break;
                        }

                        int workerId = nextWorkerId++;
                        Interlocked.Increment(ref activeWorkerCount);
                        var wt = Task.Run(async () =>
                        {
                            try
                            {
                                await RunSegmentWorkerAsync(
                                    workerId,
                                    request,
                                    transferCtx,
                                    fileHandle,
                                    metadata,
                                    coordinator,
                                    adaptive,
                                    limiter,
                                    stolenSlot,
                                    () => Volatile.Read(ref activeWorkerCount),
                                    SetFatalError,
                                    SetWarning,
                                    internalCts).ConfigureAwait(false);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref activeWorkerCount);
                            }
                        }, CancellationToken.None);

                        lock (activeWorkersLock)
                        {
                            workerTasks.Add(wt);
                        }
                    }
                }

                // Prune completed worker tasks periodically.
                int remainingTasks;
                lock (activeWorkersLock)
                {
                    workerTasks.RemoveAll(t => t.IsCompleted);
                    remainingTasks = workerTasks.Count;
                }

                long currentBytes = coordinator.GetDownloadedBytes();
                long nowTs = Stopwatch.GetTimestamp();
                double elapsedSec = (double)(nowTs - lastSampleTimestamp) / Stopwatch.Frequency;
                if (elapsedSec >= 0.15)
                {
                    double instantBps = Math.Max(0, (currentBytes - lastSampleBytes) / elapsedSec);
                    smoothedBps = smoothedBps <= 0 ? instantBps : (smoothedBps * 0.65) + (instantBps * 0.35);
                    lastSampleBytes = currentBytes;
                    lastSampleTimestamp = nowTs;

                    if (canSpawnMultiple)
                    {
                        adaptive.Evaluate(
                            smoothedBps,
                            coordinator.GetRemainingBytes(),
                            Volatile.Read(ref activeWorkerCount),
                            request.MinSplitSizeBytes);
                    }

                    EmitProgress(
                        progress,
                        request.Id,
                        DownloadEngineState.Downloading,
                        metadata.TotalLength,
                        currentBytes,
                        smoothedBps,
                        Volatile.Read(ref activeWorkerCount),
                        Math.Min(adaptive.TargetConnections, effectiveMaxWorkers),
                        coordinator.SnapshotCheckpoints(),
                        metadata,
                        Volatile.Read(ref lastWarning));
                }

                if (DateTimeOffset.UtcNow - lastCheckpointAt >= CheckpointInterval)
                {
                    lastCheckpointAt = DateTimeOffset.UtcNow;
                    await SafeCheckpointAsync(request, coordinator, metadata, CancellationToken.None).ConfigureAwait(false);
                }

                if (remainingTasks == 0)
                {
                    if (fatalErrorCode is not null || internalCts.IsCancellationRequested || !coordinator.HasPendingOrActiveWork())
                    {
                        break;
                    }

                    // If pending work remains (e.g. a worker exited during backoff), spawn a replacement.
                    if (coordinator.TryAcquireOrSteal(request.MinSplitSizeBytes, out var retrySlot) && retrySlot is not null)
                    {
                        int workerId = nextWorkerId++;
                        Interlocked.Increment(ref activeWorkerCount);
                        var wt = Task.Run(async () =>
                        {
                            try
                            {
                                await RunSegmentWorkerAsync(
                                    workerId,
                                    request,
                                    transferCtx,
                                    fileHandle,
                                    metadata,
                                    coordinator,
                                    adaptive,
                                    limiter,
                                    retrySlot,
                                    () => Volatile.Read(ref activeWorkerCount),
                                    SetFatalError,
                                    SetWarning,
                                    internalCts).ConfigureAwait(false);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref activeWorkerCount);
                            }
                        }, CancellationToken.None);

                        lock (activeWorkersLock)
                        {
                            workerTasks.Add(wt);
                        }
                    }
                    else
                    {
                        break;
                    }
                }

                try
                {
                    await Task.Delay(ProgressInterval, internalCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            // Ensure all worker tasks finish before closing the file handle.
            Task[] snapshotTasks;
            lock (activeWorkersLock)
            {
                snapshotTasks = [.. workerTasks];
            }

            if (snapshotTasks.Length > 0)
            {
                await Task.WhenAll(snapshotTasks).ConfigureAwait(false);
            }

            metadata = transferCtx.GetEffectiveMetadata(metadata);
            await SafeCheckpointAsync(request, coordinator, metadata, CancellationToken.None).ConfigureAwait(false);

            var finalCheckpoints = coordinator.SnapshotCheckpoints();
            long bytesWritten = coordinator.GetDownloadedBytes();
            string? finalWarning = Volatile.Read(ref lastWarning);

            if (cancellationToken.IsCancellationRequested && fatalErrorCode is null)
            {
                EmitProgress(progress, request.Id, DownloadEngineState.Canceled, metadata.TotalLength, bytesWritten, 0, 0, adaptive.TargetConnections, finalCheckpoints, metadata, finalWarning);
                return new DownloadResult(false, request.DestinationPath, bytesWritten, metadata, DownloadErrorCodes.Canceled, "Download canceled.", finalCheckpoints, finalWarning);
            }

            if (fatalErrorCode is not null)
            {
                EmitProgress(progress, request.Id, DownloadEngineState.Failed, metadata.TotalLength, bytesWritten, 0, 0, adaptive.TargetConnections, finalCheckpoints, metadata, fatalErrorMessage);
                return new DownloadResult(false, request.DestinationPath, bytesWritten, metadata, fatalErrorCode, fatalErrorMessage, finalCheckpoints, finalWarning);
            }

            if (!coordinator.AreAllSegmentsCompleted())
            {
                const string msg = "Download ended with incomplete segments.";
                EmitProgress(progress, request.Id, DownloadEngineState.Failed, metadata.TotalLength, bytesWritten, 0, 0, adaptive.TargetConnections, finalCheckpoints, metadata, msg);
                return new DownloadResult(false, request.DestinationPath, bytesWritten, metadata, DownloadErrorCodes.MaxRetriesExceeded, msg, finalCheckpoints, finalWarning);
            }

            if (metadata.TotalLength.HasValue)
            {
                if (!coordinator.VerifyContiguousCoverage(metadata.TotalLength.Value))
                {
                    const string msg = "Segment coverage verification failed (gap or overlap detected).";
                    return new DownloadResult(false, request.DestinationPath, bytesWritten, metadata, DownloadErrorCodes.CorruptPayloadDetected, msg, finalCheckpoints, finalWarning);
                }

                long diskLength = RandomAccess.GetLength(fileHandle);
                if (diskLength != metadata.TotalLength.Value)
                {
                    string msg = $"Temp file length mismatch: expected {metadata.TotalLength.Value}, actual {diskLength}.";
                    return new DownloadResult(false, request.DestinationPath, bytesWritten, metadata, DownloadErrorCodes.CorruptPayloadDetected, msg, finalCheckpoints, finalWarning);
                }

                bytesWritten = diskLength;
            }
            else
            {
                bytesWritten = RandomAccess.GetLength(fileHandle);
            }

            RandomAccess.FlushToDisk(fileHandle);
            fileHandle.Dispose();

            File.Move(tempPath, request.DestinationPath, overwrite: true);
            EmitProgress(progress, request.Id, DownloadEngineState.Completed, metadata.TotalLength ?? bytesWritten, bytesWritten, 0, 0, adaptive.TargetConnections, finalCheckpoints, metadata, finalWarning);
            return new DownloadResult(true, request.DestinationPath, bytesWritten, metadata, null, null, finalCheckpoints, finalWarning);
        }
        catch (OperationCanceledException)
        {
            DisposeProbeResources(ref probeStream, ref probeResponse, ref probeClient, ref initialChunk);
            var cps = coordinator.SnapshotCheckpoints();
            await SafeCheckpointAsync(request, coordinator, metadata, CancellationToken.None).ConfigureAwait(false);
            return new DownloadResult(false, request.DestinationPath, coordinator.GetDownloadedBytes(), metadata, DownloadErrorCodes.Canceled, "Download canceled.", cps);
        }
        catch (Exception ex)
        {
            DisposeProbeResources(ref probeStream, ref probeResponse, ref probeClient, ref initialChunk);
            var cps = coordinator.SnapshotCheckpoints();
            await SafeCheckpointAsync(request, coordinator, metadata, CancellationToken.None).ConfigureAwait(false);
            return new DownloadResult(false, request.DestinationPath, coordinator.GetDownloadedBytes(), metadata, ClassifyExceptionErrorCode(ex), ex.Message, cps);
        }
        finally
        {
            DisposeProbeResources(ref probeStream, ref probeResponse, ref probeClient, ref initialChunk);
        }
    }

    /// <summary>
    /// Classifies filesystem and transport exceptions into stable <see cref="DownloadErrorCodes"/> values.
    /// </summary>
    public static string ClassifyExceptionErrorCode(Exception ex)
    {
        if (ex is UnauthorizedAccessException)
        {
            return DownloadErrorCodes.AccessDenied;
        }

        if (ex is PathTooLongException or NotSupportedException or DirectoryNotFoundException or ArgumentException)
        {
            return DownloadErrorCodes.InvalidPath;
        }

        if (ex is IOException ioEx)
        {
            int win32Code = ioEx.HResult & 0xFFFF;
            if (win32Code is 112 or 39 ||
                ioEx.Message.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ||
                ioEx.Message.Contains("disk full", StringComparison.OrdinalIgnoreCase) ||
                ioEx.Message.Contains("no space left", StringComparison.OrdinalIgnoreCase))
            {
                return DownloadErrorCodes.DiskFull;
            }
        }

        return DownloadErrorCodes.HttpError;
    }

    /// <summary>
    /// Performs a lightweight single-GET metadata probe (<c>Range: bytes=0-0</c>) for UI preview
    /// (filename from Content-Disposition, total size, and Range resumability).
    /// </summary>
    public async Task<ResourceMetadata?> ProbeMetadataAsync(
        Uri url,
        ProxyConfig? proxy = null,
        IReadOnlyDictionary<string, string>? headers = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var detailed = await ProbeMetadataDetailedAsync(url, proxy, headers, credentials: null, timeout, cancellationToken)
            .ConfigureAwait(false);
        return detailed.Metadata;
    }

    /// <summary>
    /// Performs a lightweight single-GET metadata probe (<c>Range: bytes=0-0</c>) returning HTTP status
    /// and authentication challenge metadata alongside any discovered <see cref="ResourceMetadata"/>.
    /// </summary>
    public async Task<ProbeMetadataResult> ProbeMetadataDetailedAsync(
        Uri url,
        ProxyConfig? proxy = null,
        IReadOnlyDictionary<string, string>? headers = null,
        NetworkCredential? credentials = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        var effectiveProxy = proxy ?? ProxyConfig.Direct;
        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(10);

        var probeRequest = new DownloadRequest
        {
            Url = url,
            DestinationPath = Path.Combine(Path.GetTempPath(), "flowpull_probe.tmp"),
            Headers = headers,
            Credentials = credentials,
            Proxy = effectiveProxy,
            ConnectTimeout = effectiveTimeout
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(effectiveTimeout);

        using var client = WorkerHttpClientFactory.CreateClient(probeRequest);
        var (response, finalUri) = await HttpRequestHelper.SendWithRedirectsAsync(
            client,
            url,
            rangeStart: 0,
            rangeEnd: 0,
            customHeaders: headers,
            maxRedirects: probeRequest.MaxRedirects,
            cancellationToken: cts.Token,
            credentials: credentials,
            preemptiveBasicAuth: true).ConfigureAwait(false);

        using (response)
        {
            int statusCode = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized ||
                (response.StatusCode == HttpStatusCode.Forbidden && response.Headers.WwwAuthenticate.Count > 0))
            {
                var (scheme, realm) = ResponseValidator.ParseAuthChallenge(response);
                return new ProbeMetadataResult(null, statusCode, scheme, realm);
            }

            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent)
            {
                return new ProbeMetadataResult(null, statusCode);
            }

            bool supportsRange = false;
            long? totalLength = null;

            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var parsed = ResponseValidator.ParseContentRange(response.Content.Headers.ContentRange?.ToString());
                if (parsed.HasValue && parsed.Value.TotalLength.HasValue)
                {
                    supportsRange = true;
                    totalLength = parsed.Value.TotalLength.Value;
                }
            }
            else
            {
                totalLength = response.Content.Headers.ContentLength;
            }

            var meta = new ResourceMetadata(
                finalUri,
                totalLength,
                supportsRange,
                ResponseValidator.GetETag(response),
                response.Content.Headers.LastModified,
                response.Content.Headers.ContentType?.MediaType,
                ResponseValidator.ExtractFileName(response, finalUri));

            return new ProbeMetadataResult(meta, statusCode);
        }
    }

    private async Task<DownloadResult> FinalizeFromCompletedTempAsync(
        DownloadRequest request,
        string tempPath,
        ResourceMetadata metadata,
        SegmentCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cps = coordinator.SnapshotCheckpoints();
        if (File.Exists(tempPath) && metadata.TotalLength.HasValue)
        {
            var info = new FileInfo(tempPath);
            if (info.Length == metadata.TotalLength.Value)
            {
                File.Move(tempPath, request.DestinationPath, overwrite: true);
                return new DownloadResult(true, request.DestinationPath, info.Length, metadata, null, null, cps);
            }
        }

        return new DownloadResult(false, request.DestinationPath, coordinator.GetDownloadedBytes(), metadata, DownloadErrorCodes.CorruptPayloadDetected, "Completed temp file missing or length mismatch.", cps);
    }

    private async Task<ProbeOutcome> ProbeForSlotAsync(
        DownloadRequest request,
        ActiveTransferContext transferCtx,
        long rangeStart,
        long? rangeEnd,
        ResourceMetadata? baseline,
        AdaptiveConcurrencyController adaptive,
        Action<string> setWarning,
        CancellationToken cancellationToken)
    {
        bool useRangeHeader = true;
        int maxAttempts = Math.Max(1, request.MaxRetriesPerSegment);
        string? lastErrorCode = DownloadErrorCodes.HttpError;
        string? lastErrorMessage = "Probe failed.";
        ResourceMetadata? lastMetadata = baseline;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HttpClient? client = null;
            HttpResponseMessage? response = null;
            Stream? stream = null;
            byte[]? buffer = null;

            var snap = transferCtx.Snapshot();
            try
            {
                client = WorkerHttpClientFactory.CreateClient(
                    request,
                    snap.Url,
                    snap.Credentials,
                    useCredentialCache: snap.UseDigestHandshake);

                var sendResult = await HttpRequestHelper.SendWithRedirectsAsync(
                    client,
                    snap.Url,
                    useRangeHeader ? rangeStart : null,
                    useRangeHeader ? rangeEnd : null,
                    snap.Headers,
                    request.MaxRedirects,
                    cancellationToken,
                    credentials: snap.Credentials,
                    preemptiveBasicAuth: !snap.UseDigestHandshake).ConfigureAwait(false);

                response = sendResult.Response;
                Uri finalUri = sendResult.FinalUri;

                // Handle throttling (429/503) with backoff.
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
                    TimeSpan backoff = adaptive.ReportThrottleOrRejection(retryAfter, attempt);
                    lastErrorCode = DownloadErrorCodes.HttpError;
                    lastErrorMessage = $"Server returned {(int)response.StatusCode}.";
                    setWarning($"{lastErrorMessage} Backing off {backoff.TotalMilliseconds:F0} ms.");
                    DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                    await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Handle 416 Range Not Satisfiable on fresh offset-0 probe.
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && rangeStart == 0 && baseline is null)
                {
                    string? cr = response.Content.Headers.ContentRange?.ToString();
                    var parsed416 = ResponseValidator.ParseContentRange(cr);
                    if (parsed416.HasValue && parsed416.Value.TotalLength == 0)
                    {
                        var emptyMeta = new ResourceMetadata(
                            finalUri,
                            0,
                            SupportsRange: true,
                            ResponseValidator.GetETag(response),
                            response.Content.Headers.LastModified,
                            response.Content.Headers.ContentType?.MediaType,
                            ResponseValidator.ExtractFileName(response, finalUri));
                        return ProbeOutcome.Success(client, response, null, null, 0, true, emptyMeta);
                    }

                    // Server disliked Range header on GET; retry without Range.
                    useRangeHeader = false;
                    DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                    continue;
                }

                // Handle HTTP authentication challenges (401 / 403+WWW-Authenticate) and expired links (403/410).
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                {
                    int statusCode = (int)response.StatusCode;
                    var recovery = await transferCtx
                        .TryRecoverAsync(response, snap.Generation, isSecondaryWorker: false, cancellationToken)
                        .ConfigureAwait(false);
                    DisposeProbeResources(ref stream, ref response, ref client, ref buffer);

                    if (recovery.ShouldRetry)
                    {
                        // Recovery does not burn segment retry budget.
                        attempt = Math.Max(0, attempt - 1);
                        continue;
                    }

                    return ProbeOutcome.Failure(
                        recovery.FatalErrorCode ?? DownloadErrorCodes.HttpError,
                        recovery.FatalErrorMessage ?? $"Unexpected HTTP status {statusCode}.",
                        lastMetadata);
                }

                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                {
                    var statusCode = response.StatusCode;
                    lastErrorCode = DownloadErrorCodes.HttpError;
                    lastErrorMessage = $"Unexpected HTTP status {(int)statusCode} ({response.ReasonPhrase}).";
                    DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                    if ((int)statusCode >= 500 && attempt < maxAttempts)
                    {
                        TimeSpan backoff = adaptive.ReportTransientError(attempt);
                        await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    return ProbeOutcome.Failure(lastErrorCode, lastErrorMessage, lastMetadata);
                }

                // If resuming, validate validators & Content-Range before reading bytes.
                bool allowValidatorChange = transferCtx.AllowValidatorChange;
                ResourceMetadata? effectiveBaseline = transferCtx.GetEffectiveMetadata(baseline);
                if (effectiveBaseline is not null)
                {
                    var headerCheck = ResponseValidator.ValidateResumeProbeHeaders(
                        response,
                        rangeStart,
                        effectiveBaseline,
                        allowValidatorChange);
                    if (!headerCheck.IsValid)
                    {
                        DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                        if (headerCheck.IsFatal)
                        {
                            return ProbeOutcome.Failure(headerCheck.ErrorCode!, headerCheck.Reason!, effectiveBaseline);
                        }

                        lastErrorCode = headerCheck.ErrorCode;
                        lastErrorMessage = headerCheck.Reason;
                        setWarning(headerCheck.Reason!);
                        TimeSpan backoff = adaptive.ReportThrottleOrRejection(null, attempt);
                        await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                // Parse metadata from response.
                bool supportsRange = false;
                long? totalLength = null;

                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    string? cr = response.Content.Headers.ContentRange?.ToString();
                    var parsed = ResponseValidator.ParseContentRange(cr);
                    if (!parsed.HasValue || !parsed.Value.HasRange || parsed.Value.Start != rangeStart)
                    {
                        lastErrorCode = DownloadErrorCodes.InvalidContentRange;
                        lastErrorMessage = $"Invalid Content-Range header on 206 response: '{cr}'.";
                        DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                        TimeSpan backoff = adaptive.ReportThrottleOrRejection(null, attempt);
                        await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    supportsRange = parsed.Value.TotalLength.HasValue;
                    totalLength = parsed.Value.TotalLength;
                }
                else
                {
                    totalLength = response.Content.Headers.ContentLength;
                    supportsRange = false;
                }

                ResourceMetadata candidateMetadata;
                if (effectiveBaseline is null)
                {
                    candidateMetadata = new ResourceMetadata(
                        finalUri,
                        totalLength,
                        supportsRange,
                        ResponseValidator.GetETag(response),
                        response.Content.Headers.LastModified,
                        response.Content.Headers.ContentType?.MediaType,
                        ResponseValidator.ExtractFileName(response, finalUri));
                    if (allowValidatorChange)
                    {
                        transferCtx.AdoptRefreshedMetadata(candidateMetadata);
                    }
                }
                else if (allowValidatorChange ||
                         (string.IsNullOrWhiteSpace(effectiveBaseline.ETag) && !effectiveBaseline.LastModified.HasValue))
                {
                    candidateMetadata = effectiveBaseline with
                    {
                        FinalUrl = finalUri,
                        ETag = ResponseValidator.GetETag(response),
                        LastModified = response.Content.Headers.LastModified
                    };
                    transferCtx.AdoptRefreshedMetadata(candidateMetadata);
                }
                else
                {
                    candidateMetadata = effectiveBaseline;
                }

                lastMetadata = candidateMetadata;

                // Read initial chunk BEFORE touching disk to catch disguised error bodies ("too many connections", HTML error pages).
                stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                buffer = ArrayPool<byte>.Shared.Rent(DefaultReadBufferSize);
                int bytesRead = await ReadWithWatchdogAsync(stream, buffer.AsMemory(0, DefaultReadBufferSize), request.StallTimeout, cancellationToken).ConfigureAwait(false);

                bool reachedEof = false;
                if (bytesRead == 0)
                {
                    reachedEof = true;
                }
                else if (response.Content.Headers.ContentLength.HasValue && bytesRead >= response.Content.Headers.ContentLength.Value)
                {
                    reachedEof = true;
                }
                else if (bytesRead < 2048)
                {
                    // Peek once more so short error bodies that arrive split across packets still register as EOF.
                    int extra = await ReadWithWatchdogAsync(stream, buffer.AsMemory(bytesRead, DefaultReadBufferSize - bytesRead), request.StallTimeout, cancellationToken).ConfigureAwait(false);
                    if (extra == 0)
                    {
                        reachedEof = true;
                    }
                    else
                    {
                        bytesRead += extra;
                    }
                }

                var payloadCheck = ResponseValidator.ValidateInitialPayloadBytes(
                    buffer.AsSpan(0, bytesRead),
                    reachedEof,
                    rangeStart,
                    response.Content.Headers.ContentType?.MediaType,
                    effectiveBaseline,
                    finalUri,
                    candidateMetadata.TotalLength);

                if (!payloadCheck.IsValid)
                {
                    lastErrorCode = payloadCheck.ErrorCode;
                    lastErrorMessage = payloadCheck.Reason;
                    setWarning($"{payloadCheck.Reason} Retrying ({attempt}/{maxAttempts}).");
                    DisposeProbeResources(ref stream, ref response, ref client, ref buffer);

                    if (attempt < maxAttempts)
                    {
                        TimeSpan backoff = adaptive.ReportThrottleOrRejection(null, attempt);
                        await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    return ProbeOutcome.Failure(lastErrorCode!, lastErrorMessage!, lastMetadata);
                }

                if (!string.IsNullOrWhiteSpace(payloadCheck.Warning))
                {
                    setWarning(payloadCheck.Warning);
                }

                return ProbeOutcome.Success(client, response, stream, buffer, bytesRead, reachedEof, candidateMetadata);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                lastErrorCode = DownloadErrorCodes.HttpError;
                lastErrorMessage = ex.Message;
                setWarning($"Probe error: {ex.Message}. Retrying ({attempt}/{maxAttempts}).");
                TimeSpan backoff = ex is TimeoutException
                    ? adaptive.ReportStall(attempt)
                    : adaptive.ReportTransientError(attempt);
                await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                return ProbeOutcome.Failure(DownloadErrorCodes.HttpError, ex.Message, lastMetadata);
            }
        }

        return ProbeOutcome.Failure(lastErrorCode ?? DownloadErrorCodes.MaxRetriesExceeded, lastErrorMessage ?? "Max retries exceeded.", lastMetadata);
    }

    private async Task RunProbeWorkerAsync(
        int workerId,
        DownloadRequest request,
        ActiveTransferContext transferCtx,
        SafeFileHandle fileHandle,
        ResourceMetadata metadata,
        SegmentCoordinator coordinator,
        AdaptiveConcurrencyController adaptive,
        CompositeByteRateLimiter limiter,
        SegmentSlot initialSlot,
        HttpClient client,
        HttpResponseMessage response,
        Stream stream,
        byte[] initialChunk,
        int initialChunkLength,
        bool initialChunkEof,
        bool canSpawnMultiple,
        Func<int> getActiveWorkers,
        Action<string, string> setFatalError,
        Action<string> setWarning,
        CancellationTokenSource linkedCts)
    {
        bool completed = false;
        try
        {
            using (client)
            using (response)
            using (stream)
            {
                // First write the already-validated initial chunk from the probe.
                if (initialChunkLength > 0)
                {
                    int written = 0;
                    while (written < initialChunkLength)
                    {
                        int chunkToReserve = initialChunkLength - written;
                        if (!initialSlot.TryReserveWrite(chunkToReserve, out long writeOffset, out int granted))
                        {
                            // Victim boundary was already shrunk before this write completed.
                            completed = initialSlot.IsComplete;
                            break;
                        }

                        try
                        {
                            await limiter.AcquireAsync(granted, linkedCts.Token).ConfigureAwait(false);
                            await RandomAccess.WriteAsync(fileHandle, initialChunk.AsMemory(written, granted), writeOffset, linkedCts.Token).ConfigureAwait(false);
                            initialSlot.CommitWrite(writeOffset + granted);
                            written += granted;
                        }
                        catch
                        {
                            initialSlot.RollbackReservation();
                            throw;
                        }
                    }
                }

                ArrayPool<byte>.Shared.Return(initialChunk);
                initialChunk = null!;

                if (initialSlot.IsComplete)
                {
                    completed = true;
                }
                else if (initialChunkEof && initialSlot.IsUnknownLength)
                {
                    completed = true;
                }
                else
                {
                    completed = await StreamIntoSlotAsync(
                        stream,
                        fileHandle,
                        initialSlot,
                        limiter,
                        request.StallTimeout,
                        linkedCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cleanly stop at exact committed position.
        }
        catch (Exception ex)
        {
            string classified = ClassifyExceptionErrorCode(ex);
            if (classified is DownloadErrorCodes.DiskFull or DownloadErrorCodes.AccessDenied or DownloadErrorCodes.InvalidPath)
            {
                setFatalError(classified, ex.Message);
                await linkedCts.CancelAsync().ConfigureAwait(false);
            }
            else
            {
                setWarning($"Worker #{workerId} interrupted: {ex.Message}");
                if (ex is TimeoutException)
                {
                    adaptive.ReportStall(1);
                }
            }
        }
        finally
        {
            if (initialChunk is not null)
            {
                ArrayPool<byte>.Shared.Return(initialChunk);
            }

            coordinator.ReleaseSegment(initialSlot, completed);
        }

        // Continue helping as a regular worker if the download is ranged and we haven't exceeded target.
        if (canSpawnMultiple && !linkedCts.IsCancellationRequested)
        {
            await WorkerLoopAsync(
                workerId,
                request,
                transferCtx,
                fileHandle,
                metadata,
                coordinator,
                adaptive,
                limiter,
                getActiveWorkers,
                setFatalError,
                setWarning,
                linkedCts).ConfigureAwait(false);
        }
        else if (!completed && !linkedCts.IsCancellationRequested)
        {
            // Non-ranged download dropped mid-stream; retry cleanly from offset 0.
            await RetrySingleStreamLoopAsync(
                request,
                transferCtx,
                fileHandle,
                metadata,
                coordinator,
                adaptive,
                limiter,
                setFatalError,
                setWarning,
                linkedCts).ConfigureAwait(false);
        }
    }

    private async Task RunSegmentWorkerAsync(
        int workerId,
        DownloadRequest request,
        ActiveTransferContext transferCtx,
        SafeFileHandle fileHandle,
        ResourceMetadata metadata,
        SegmentCoordinator coordinator,
        AdaptiveConcurrencyController adaptive,
        CompositeByteRateLimiter limiter,
        SegmentSlot firstSlot,
        Func<int> getActiveWorkers,
        Action<string, string> setFatalError,
        Action<string> setWarning,
        CancellationTokenSource linkedCts)
    {
        await ProcessSingleSlotAsync(
            workerId,
            request,
            transferCtx,
            fileHandle,
            metadata,
            coordinator,
            adaptive,
            limiter,
            firstSlot,
            setFatalError,
            setWarning,
            linkedCts).ConfigureAwait(false);

        await WorkerLoopAsync(
            workerId,
            request,
            transferCtx,
            fileHandle,
            metadata,
            coordinator,
            adaptive,
            limiter,
            getActiveWorkers,
            setFatalError,
            setWarning,
            linkedCts).ConfigureAwait(false);
    }

    private async Task WorkerLoopAsync(
        int workerId,
        DownloadRequest request,
        ActiveTransferContext transferCtx,
        SafeFileHandle fileHandle,
        ResourceMetadata metadata,
        SegmentCoordinator coordinator,
        AdaptiveConcurrencyController adaptive,
        CompositeByteRateLimiter limiter,
        Func<int> getActiveWorkers,
        Action<string, string> setFatalError,
        Action<string> setWarning,
        CancellationTokenSource linkedCts)
    {
        while (!linkedCts.IsCancellationRequested)
        {
            if (getActiveWorkers() > adaptive.TargetConnections)
            {
                return;
            }

            if (!coordinator.TryAcquireOrSteal(request.MinSplitSizeBytes, out var slot) || slot is null)
            {
                return;
            }

            await ProcessSingleSlotAsync(
                workerId,
                request,
                transferCtx,
                fileHandle,
                metadata,
                coordinator,
                adaptive,
                limiter,
                slot,
                setFatalError,
                setWarning,
                linkedCts).ConfigureAwait(false);
        }
    }

    private async Task ProcessSingleSlotAsync(
        int workerId,
        DownloadRequest request,
        ActiveTransferContext transferCtx,
        SafeFileHandle fileHandle,
        ResourceMetadata metadata,
        SegmentCoordinator coordinator,
        AdaptiveConcurrencyController adaptive,
        CompositeByteRateLimiter limiter,
        SegmentSlot slot,
        Action<string, string> setFatalError,
        Action<string> setWarning,
        CancellationTokenSource linkedCts)
    {
        int attempt = 0;
        int maxAttempts = Math.Max(1, request.MaxRetriesPerSegment);
        bool completed = false;

        try
        {
            while (!linkedCts.IsCancellationRequested && !slot.IsComplete)
            {
                attempt++;
                long startOffset = slot.Position;
                long endOffset = slot.End;

                if (endOffset >= 0 && startOffset > endOffset)
                {
                    completed = true;
                    break;
                }

                HttpClient? client = null;
                HttpResponseMessage? response = null;
                Stream? stream = null;
                byte[]? buffer = null;

                var snap = transferCtx.Snapshot();
                ResourceMetadata effectiveMeta = transferCtx.GetEffectiveMetadata(metadata);
                Uri requestUrl = transferCtx.HasRefreshedUrl ? snap.Url : effectiveMeta.FinalUrl;

                try
                {
                    client = WorkerHttpClientFactory.CreateClient(
                        request,
                        requestUrl,
                        snap.Credentials,
                        useCredentialCache: snap.UseDigestHandshake);

                    var sendResult = await HttpRequestHelper.SendWithRedirectsAsync(
                        client,
                        requestUrl,
                        startOffset,
                        endOffset >= 0 ? endOffset : null,
                        snap.Headers,
                        request.MaxRedirects,
                        linkedCts.Token,
                        credentials: snap.Credentials,
                        preemptiveBasicAuth: !snap.UseDigestHandshake).ConfigureAwait(false);

                    response = sendResult.Response;
                    Uri finalUri = sendResult.FinalUri;

                    if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                    {
                        TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
                        TimeSpan backoff = adaptive.ReportThrottleOrRejection(retryAfter, attempt);
                        setWarning($"Worker #{workerId} throttled ({(int)response.StatusCode}), backing off {backoff.TotalMilliseconds:F0} ms.");
                        DisposeProbeResources(ref stream, ref response, ref client, ref buffer);

                        if (attempt >= maxAttempts)
                        {
                            break;
                        }

                        await Task.Delay(backoff, linkedCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                    {
                        int statusCode = (int)response.StatusCode;
                        var recovery = await transferCtx
                            .TryRecoverAsync(response, snap.Generation, isSecondaryWorker: true, linkedCts.Token)
                            .ConfigureAwait(false);
                        DisposeProbeResources(ref stream, ref response, ref client, ref buffer);

                        if (recovery.ShouldRetry)
                        {
                            attempt = Math.Max(0, attempt - 1);
                            continue;
                        }

                        setFatalError(
                            recovery.FatalErrorCode ?? DownloadErrorCodes.HttpError,
                            recovery.FatalErrorMessage ?? $"Unexpected HTTP status {statusCode}.");
                        coordinator.MarkFailed(slot);
                        await linkedCts.CancelAsync().ConfigureAwait(false);
                        return;
                    }

                    bool allowValidatorChange = transferCtx.AllowValidatorChange;
                    effectiveMeta = transferCtx.GetEffectiveMetadata(metadata);
                    var headerValidation = ResponseValidator.ValidateSecondaryResponseHeaders(
                        response,
                        startOffset,
                        effectiveMeta,
                        allowValidatorChange);
                    if (!headerValidation.IsValid)
                    {
                        DisposeProbeResources(ref stream, ref response, ref client, ref buffer);

                        if (headerValidation.IsFatal)
                        {
                            setFatalError(headerValidation.ErrorCode!, headerValidation.Reason!);
                            coordinator.MarkFailed(slot);
                            await linkedCts.CancelAsync().ConfigureAwait(false);
                            return;
                        }

                        setWarning($"Worker #{workerId} rejected header: {headerValidation.Reason}");
                        TimeSpan backoff = adaptive.ReportThrottleOrRejection(null, attempt);
                        if (attempt >= maxAttempts)
                        {
                            break;
                        }

                        await Task.Delay(backoff, linkedCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (allowValidatorChange)
                    {
                        effectiveMeta = effectiveMeta with
                        {
                            FinalUrl = finalUri,
                            ETag = ResponseValidator.GetETag(response),
                            LastModified = response.Content.Headers.LastModified
                        };
                        transferCtx.AdoptRefreshedMetadata(effectiveMeta);
                    }

                    stream = await response.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);

                    // Validate initial chunk of this secondary segment BEFORE writing to disk.
                    buffer = ArrayPool<byte>.Shared.Rent(DefaultReadBufferSize);
                    int initialRead = await ReadWithWatchdogAsync(stream, buffer.AsMemory(0, DefaultReadBufferSize), request.StallTimeout, linkedCts.Token).ConfigureAwait(false);
                    bool initialEof = initialRead == 0;

                    if (initialRead > 0)
                    {
                        var payloadValidation = ResponseValidator.ValidateInitialPayloadBytes(
                            buffer.AsSpan(0, initialRead),
                            reachedEof: false,
                            startOffset,
                            response.Content.Headers.ContentType?.MediaType,
                            effectiveMeta,
                            effectiveMeta.FinalUrl,
                            effectiveMeta.TotalLength);

                        if (!payloadValidation.IsValid)
                        {
                            setWarning($"Worker #{workerId} rejected payload: {payloadValidation.Reason}");
                            DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                            TimeSpan backoff = adaptive.ReportThrottleOrRejection(null, attempt);
                            if (attempt >= maxAttempts)
                            {
                                break;
                            }

                            await Task.Delay(backoff, linkedCts.Token).ConfigureAwait(false);
                            continue;
                        }

                        int written = 0;
                        while (written < initialRead)
                        {
                            int toReserve = initialRead - written;
                            if (!slot.TryReserveWrite(toReserve, out long writeOffset, out int granted))
                            {
                                completed = slot.IsComplete;
                                break;
                            }

                            try
                            {
                                await limiter.AcquireAsync(granted, linkedCts.Token).ConfigureAwait(false);
                                await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(written, granted), writeOffset, linkedCts.Token).ConfigureAwait(false);
                                slot.CommitWrite(writeOffset + granted);
                                written += granted;
                            }
                            catch
                            {
                                slot.RollbackReservation();
                                throw;
                            }
                        }
                    }

                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = null;

                    if (slot.IsComplete)
                    {
                        completed = true;
                        break;
                    }

                    if (!initialEof)
                    {
                        completed = await StreamIntoSlotAsync(
                            stream,
                            fileHandle,
                            slot,
                            limiter,
                            request.StallTimeout,
                            linkedCts.Token).ConfigureAwait(false);
                    }

                    if (completed)
                    {
                        break;
                    }

                    // Connection closed early mid-segment; reset retry budget slightly if we made forward progress.
                    if (slot.Position > startOffset)
                    {
                        attempt = Math.Max(0, attempt - 1);
                    }

                    TimeSpan dropBackoff = adaptive.ReportTransientError(attempt);
                    if (attempt >= maxAttempts)
                    {
                        break;
                    }

                    await Task.Delay(dropBackoff, linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
                {
                    break;
                }
                catch (TimeoutException)
                {
                    setWarning($"Worker #{workerId} stalled (0 B/s). Reconnecting.");
                    TimeSpan stallBackoff = adaptive.ReportStall(attempt);
                    if (attempt >= maxAttempts)
                    {
                        break;
                    }

                    try
                    {
                        await Task.Delay(stallBackoff, linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    string classified = ClassifyExceptionErrorCode(ex);
                    if (classified is DownloadErrorCodes.DiskFull or DownloadErrorCodes.AccessDenied or DownloadErrorCodes.InvalidPath)
                    {
                        setFatalError(classified, ex.Message);
                        await linkedCts.CancelAsync().ConfigureAwait(false);
                        break;
                    }

                    setWarning($"Worker #{workerId} error: {ex.Message}");
                    if (attempt >= maxAttempts)
                    {
                        break;
                    }

                    TimeSpan errBackoff = adaptive.ReportTransientError(attempt);
                    try
                    {
                        await Task.Delay(errBackoff, linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                finally
                {
                    DisposeProbeResources(ref stream, ref response, ref client, ref buffer);
                }
            }
        }
        finally
        {
            coordinator.ReleaseSegment(slot, completed);
        }

        if (!completed && !slot.IsComplete && !linkedCts.IsCancellationRequested && attempt >= maxAttempts)
        {
            setFatalError(DownloadErrorCodes.MaxRetriesExceeded, $"Worker #{workerId} exceeded {maxAttempts} retries on segment {slot.Id}.");
            await linkedCts.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task RetrySingleStreamLoopAsync(
        DownloadRequest request,
        ActiveTransferContext transferCtx,
        SafeFileHandle fileHandle,
        ResourceMetadata metadata,
        SegmentCoordinator coordinator,
        AdaptiveConcurrencyController adaptive,
        CompositeByteRateLimiter limiter,
        Action<string, string> setFatalError,
        Action<string> setWarning,
        CancellationTokenSource linkedCts)
    {
        for (int attempt = 1; attempt <= Math.Max(1, request.MaxRetriesPerSegment); attempt++)
        {
            if (linkedCts.IsCancellationRequested)
            {
                return;
            }

            TimeSpan backoff = adaptive.ReportTransientError(attempt);
            await Task.Delay(backoff, linkedCts.Token).ConfigureAwait(false);

            var effectiveMeta = transferCtx.GetEffectiveMetadata(metadata);
            var outcome = await ProbeForSlotAsync(request, transferCtx, 0, null, effectiveMeta, adaptive, setWarning, linkedCts.Token).ConfigureAwait(false);
            if (!outcome.Succeeded)
            {
                setFatalError(outcome.ErrorCode ?? DownloadErrorCodes.HttpError, outcome.ErrorMessage ?? "Retry failed.");
                await linkedCts.CancelAsync().ConfigureAwait(false);
                return;
            }

            var slot = coordinator.InitializeUnknownLength(effectiveMeta.TotalLength, supportsRange: false);
            bool completed = false;
            byte[]? chunk = outcome.InitialChunk;
            try
            {
                RandomAccess.SetLength(fileHandle, 0);
                using (outcome.Client)
                using (outcome.Response)
                using (outcome.Stream)
                {
                    if (chunk is not null && outcome.InitialChunkLength > 0)
                    {
                        if (slot.TryReserveWrite(outcome.InitialChunkLength, out long offset, out int granted))
                        {
                            await limiter.AcquireAsync(granted, linkedCts.Token).ConfigureAwait(false);
                            await RandomAccess.WriteAsync(fileHandle, chunk.AsMemory(0, granted), offset, linkedCts.Token).ConfigureAwait(false);
                            slot.CommitWrite(offset + granted);
                        }

                        ArrayPool<byte>.Shared.Return(chunk);
                        chunk = null;
                    }

                    completed = outcome.InitialChunkEof ||
                                await StreamIntoSlotAsync(outcome.Stream!, fileHandle, slot, limiter, request.StallTimeout, linkedCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                string classified = ClassifyExceptionErrorCode(ex);
                if (classified is DownloadErrorCodes.DiskFull or DownloadErrorCodes.AccessDenied or DownloadErrorCodes.InvalidPath)
                {
                    setFatalError(classified, ex.Message);
                    await linkedCts.CancelAsync().ConfigureAwait(false);
                    return;
                }

                if (attempt >= request.MaxRetriesPerSegment || linkedCts.IsCancellationRequested)
                {
                    setFatalError(classified, $"Single-stream retry failed: {ex.Message}");
                    await linkedCts.CancelAsync().ConfigureAwait(false);
                    return;
                }

                setWarning($"Single-stream retry {attempt} failed: {ex.Message}");
            }
            finally
            {
                if (chunk is not null)
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }

                coordinator.ReleaseSegment(slot, completed);
            }

            if (completed)
            {
                return;
            }
        }

        setFatalError(DownloadErrorCodes.MaxRetriesExceeded, "Single-stream download exceeded retry limit.");
        await linkedCts.CancelAsync().ConfigureAwait(false);
    }

    private static async Task<bool> StreamIntoSlotAsync(
        Stream stream,
        SafeFileHandle fileHandle,
        SegmentSlot slot,
        CompositeByteRateLimiter limiter,
        TimeSpan stallTimeout,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultReadBufferSize);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (slot.IsComplete)
                {
                    return true;
                }

                int maxChunk = limiter.GetRecommendedReadChunkSize(DefaultReadBufferSize);
                long remaining = slot.RemainingBytes;
                if (remaining == 0)
                {
                    return true;
                }

                if (remaining > 0)
                {
                    maxChunk = (int)Math.Min(maxChunk, remaining);
                }

                int bytesRead = await ReadWithWatchdogAsync(stream, buffer.AsMemory(0, maxChunk), stallTimeout, cancellationToken)
                    .ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    return slot.IsUnknownLength || slot.IsComplete;
                }

                int written = 0;
                while (written < bytesRead)
                {
                    int toReserve = bytesRead - written;
                    if (!slot.TryReserveWrite(toReserve, out long writeOffset, out int granted))
                    {
                        return slot.IsComplete;
                    }

                    try
                    {
                        await limiter.AcquireAsync(granted, cancellationToken).ConfigureAwait(false);
                        await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(written, granted), writeOffset, cancellationToken)
                            .ConfigureAwait(false);
                        slot.CommitWrite(writeOffset + granted);
                        written += granted;
                    }
                    catch
                    {
                        slot.RollbackReservation();
                        throw;
                    }
                }
            }

            return slot.IsComplete;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<int> ReadWithWatchdogAsync(
        Stream stream,
        Memory<byte> destination,
        TimeSpan stallTimeout,
        CancellationToken cancellationToken)
    {
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (stallTimeout > TimeSpan.Zero && stallTimeout != Timeout.InfiniteTimeSpan)
        {
            watchdogCts.CancelAfter(stallTimeout);
        }

        try
        {
            return await stream.ReadAsync(destination, watchdogCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && watchdogCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Stream read stalled for {stallTimeout.TotalMilliseconds:F0} ms.");
        }
    }

    private static void DisposeProbeResources(
        ref Stream? stream,
        ref HttpResponseMessage? response,
        ref HttpClient? client,
        ref byte[]? buffer)
    {
        stream?.Dispose();
        stream = null;
        response?.Dispose();
        response = null;
        client?.Dispose();
        client = null;
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = null;
        }
    }

    private static void EnsureParentDirectoryExists(string filePath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static void EmitProgress(
        IProgress<DownloadProgressSnapshot>? progress,
        Guid downloadId,
        DownloadEngineState state,
        long? totalBytes,
        long downloadedBytes,
        double bytesPerSecond,
        int activeWorkers,
        int targetWorkers,
        IReadOnlyList<SegmentCheckpoint> segments,
        ResourceMetadata? metadata,
        string? lastWarning = null)
    {
        if (progress is null)
        {
            return;
        }

        TimeSpan? eta = null;
        if (totalBytes.HasValue && totalBytes.Value > downloadedBytes && bytesPerSecond > 1)
        {
            double seconds = (totalBytes.Value - downloadedBytes) / bytesPerSecond;
            if (seconds < TimeSpan.MaxValue.TotalSeconds / 2)
            {
                eta = TimeSpan.FromSeconds(seconds);
            }
        }

        progress.Report(new DownloadProgressSnapshot(
            downloadId,
            state,
            totalBytes,
            downloadedBytes,
            bytesPerSecond,
            eta,
            activeWorkers,
            targetWorkers,
            segments,
            metadata,
            lastWarning));
    }

    private static async Task SafeCheckpointAsync(
        DownloadRequest request,
        SegmentCoordinator coordinator,
        ResourceMetadata? metadata,
        CancellationToken cancellationToken)
    {
        if (request.OnCheckpointAsync is null)
        {
            return;
        }

        try
        {
            await request.OnCheckpointAsync(coordinator.SnapshotCheckpoints(), metadata, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Never let checkpoint observer errors corrupt download execution.
        }
    }

    private sealed class ActiveTransferContext : IDisposable
    {
        private readonly DownloadRequest _request;
        private readonly Lock _lock = new();
        private readonly SemaphoreSlim _recoveryGate = new(1, 1);

        private Uri _currentUrl;
        private Dictionary<string, string>? _currentHeaders;
        private NetworkCredential? _currentCredentials;
        private bool _useDigestHandshake;
        private bool _hasRefreshedUrl;
        private bool _validatorsResetByRefresh;
        private ResourceMetadata? _refreshedMetadata;
        private int _generation;
        private int _linkRefreshAttempts;
        private int _authPromptAttempts;
        private bool _linkRefreshDeclined;
        private bool _authPromptDeclined;

        public ActiveTransferContext(DownloadRequest request)
        {
            _request = request;
            _currentUrl = request.Url;
            _currentHeaders = request.Headers is not null
                ? new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase)
                : null;
            _currentCredentials = request.Credentials;
        }

        public bool AllowValidatorChange
        {
            get
            {
                lock (_lock)
                {
                    return _validatorsResetByRefresh;
                }
            }
        }

        public bool HasRefreshedUrl
        {
            get
            {
                lock (_lock)
                {
                    return _hasRefreshedUrl;
                }
            }
        }

        public TransferSnapshot Snapshot()
        {
            lock (_lock)
            {
                var headersCopy = _currentHeaders is not null
                    ? new Dictionary<string, string>(_currentHeaders, StringComparer.OrdinalIgnoreCase)
                    : null;
                return new TransferSnapshot(_currentUrl, headersCopy, _currentCredentials, _useDigestHandshake, _generation);
            }
        }

        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(fallback))]
        public ResourceMetadata? GetEffectiveMetadata(ResourceMetadata? fallback)
        {
            lock (_lock)
            {
                return _refreshedMetadata ?? fallback;
            }
        }

        public void AdoptRefreshedMetadata(ResourceMetadata metadata)
        {
            lock (_lock)
            {
                _refreshedMetadata = metadata;
                _validatorsResetByRefresh = false;
            }
        }

        public async Task<RecoveryOutcome> TryRecoverAsync(
            HttpResponseMessage response,
            int seenGeneration,
            bool isSecondaryWorker,
            CancellationToken cancellationToken)
        {
            bool isAuthChallenge = response.StatusCode == HttpStatusCode.Unauthorized ||
                                   (response.StatusCode == HttpStatusCode.Forbidden && response.Headers.WwwAuthenticate.Count > 0);
            int statusCode = (int)response.StatusCode;

            await _recoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Uri currentUrl;
                NetworkCredential? currentCreds;
                bool useDigest;
                int currentGen;
                bool declined;
                int attempts;

                lock (_lock)
                {
                    currentGen = _generation;
                    if (currentGen != seenGeneration)
                    {
                        // Another worker already completed recovery while we waited.
                        return RecoveryOutcome.Retry;
                    }

                    currentUrl = _currentUrl;
                    currentCreds = _currentCredentials;
                    useDigest = _useDigestHandshake;
                    declined = isAuthChallenge ? _authPromptDeclined : _linkRefreshDeclined;
                    attempts = isAuthChallenge ? _authPromptAttempts : _linkRefreshAttempts;
                }

                if (isAuthChallenge)
                {
                    var (scheme, realm) = ResponseValidator.ParseAuthChallenge(response);
                    if (string.Equals(scheme, "Digest", StringComparison.OrdinalIgnoreCase) &&
                        currentCreds is not null &&
                        !useDigest)
                    {
                        lock (_lock)
                        {
                            _useDigestHandshake = true;
                            _generation++;
                        }

                        return RecoveryOutcome.Retry;
                    }

                    if (declined || attempts >= 2 || _request.OnCredentialsRequestedAsync is null)
                    {
                        return RecoveryOutcome.Fatal(
                            DownloadErrorCodes.AuthenticationRequired,
                            $"HTTP {statusCode} authentication required.");
                    }

                    var credsResult = await _request
                        .OnCredentialsRequestedAsync(
                            new CredentialsRequestContext(_request.Id, currentUrl, statusCode, scheme, realm),
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (credsResult is null)
                    {
                        lock (_lock)
                        {
                            _authPromptDeclined = true;
                        }

                        return RecoveryOutcome.Fatal(
                            DownloadErrorCodes.AuthenticationRequired,
                            $"HTTP {statusCode} authentication required.");
                    }

                    lock (_lock)
                    {
                        _currentCredentials = new NetworkCredential(credsResult.Username, credsResult.Password);
                        _useDigestHandshake = string.Equals(scheme, "Digest", StringComparison.OrdinalIgnoreCase);
                        _currentHeaders?.Remove("Authorization");
                        _authPromptAttempts++;
                        _generation++;
                    }

                    return RecoveryOutcome.Retry;
                }

                if (declined || attempts >= 2 || _request.OnLinkRefreshRequestedAsync is null)
                {
                    return RecoveryOutcome.Fatal(
                        DownloadErrorCodes.LinkExpired,
                        $"HTTP {statusCode} download link expired or access denied.");
                }

                var refreshed = await _request
                    .OnLinkRefreshRequestedAsync(
                        new LinkRefreshContext(_request.Id, currentUrl, statusCode, isSecondaryWorker),
                        cancellationToken)
                    .ConfigureAwait(false);

                if (refreshed is null)
                {
                    lock (_lock)
                    {
                        _linkRefreshDeclined = true;
                    }

                    return RecoveryOutcome.Fatal(
                        DownloadErrorCodes.LinkExpired,
                        $"HTTP {statusCode} download link expired or access denied.");
                }

                lock (_lock)
                {
                    _currentUrl = refreshed.Url;
                    _hasRefreshedUrl = true;
                    if (refreshed.Headers is not null)
                    {
                        _currentHeaders ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (k, v) in refreshed.Headers)
                        {
                            if (!string.IsNullOrWhiteSpace(k))
                            {
                                _currentHeaders[k] = v;
                            }
                        }
                    }

                    _validatorsResetByRefresh = true;
                    _linkRefreshAttempts++;
                    _generation++;
                }

                return RecoveryOutcome.Retry;
            }
            finally
            {
                _recoveryGate.Release();
            }
        }

        public void Dispose() => _recoveryGate.Dispose();
    }

    private sealed record TransferSnapshot(
        Uri Url,
        IReadOnlyDictionary<string, string>? Headers,
        NetworkCredential? Credentials,
        bool UseDigestHandshake,
        int Generation);

    private readonly record struct RecoveryOutcome(bool ShouldRetry, string? FatalErrorCode, string? FatalErrorMessage)
    {
        public static RecoveryOutcome Retry { get; } = new(true, null, null);
        public static RecoveryOutcome Fatal(string code, string message) => new(false, code, message);
    }

    private sealed record ProbeOutcome(
        bool Succeeded,
        HttpClient? Client,
        HttpResponseMessage? Response,
        Stream? Stream,
        byte[]? InitialChunk,
        int InitialChunkLength,
        bool InitialChunkEof,
        ResourceMetadata? Metadata,
        string? ErrorCode,
        string? ErrorMessage)
    {
        public static ProbeOutcome Success(
            HttpClient client,
            HttpResponseMessage response,
            Stream? stream,
            byte[]? initialChunk,
            int initialChunkLength,
            bool initialChunkEof,
            ResourceMetadata metadata) =>
            new(true, client, response, stream, initialChunk, initialChunkLength, initialChunkEof, metadata, null, null);

        public static ProbeOutcome Failure(string errorCode, string errorMessage, ResourceMetadata? metadata) =>
            new(false, null, null, null, null, 0, false, metadata, errorCode, errorMessage);
    }
}
