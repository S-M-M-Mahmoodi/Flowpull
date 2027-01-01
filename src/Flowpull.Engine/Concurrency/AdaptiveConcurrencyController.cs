namespace Flowpull.Engine.Concurrency;

/// <summary>
/// Dynamically scales worker count based on observed aggregate throughput,
/// throttling responses (429/503), and stalled 0 B/s connections.
/// </summary>
internal sealed class AdaptiveConcurrencyController
{
    private readonly Lock _gate = new();
    private readonly int _maxConnections;
    private readonly TimeSpan _evaluationInterval;
    private readonly TimeSpan _initialBackoff;
    private readonly TimeSpan _maxBackoff;

    private int _targetConnections;
    private int _softMaxConnections;
    private double _baselineThroughputBps;
    private bool _hasBaseline;
    private DateTimeOffset _cooldownUntil;
    private DateTimeOffset _lastEvaluationAt;

    public AdaptiveConcurrencyController(
        int initialConnections,
        int maxConnections,
        TimeSpan evaluationInterval,
        TimeSpan initialBackoff,
        TimeSpan maxBackoff)
    {
        _maxConnections = Math.Clamp(maxConnections, 1, 32);
        _targetConnections = Math.Clamp(initialConnections, 1, _maxConnections);
        _softMaxConnections = _maxConnections;
        _evaluationInterval = evaluationInterval > TimeSpan.Zero ? evaluationInterval : TimeSpan.FromSeconds(2);
        _initialBackoff = initialBackoff > TimeSpan.Zero ? initialBackoff : TimeSpan.FromMilliseconds(250);
        _maxBackoff = maxBackoff >= _initialBackoff ? maxBackoff : _initialBackoff;
        _lastEvaluationAt = DateTimeOffset.UtcNow;
    }

    public int TargetConnections
    {
        get
        {
            lock (_gate)
            {
                return _targetConnections;
            }
        }
    }

    public int SoftMaxConnections
    {
        get
        {
            lock (_gate)
            {
                return _softMaxConnections;
            }
        }
    }

    public int Evaluate(double currentThroughputBps, long remainingBytes, int activeWorkers, long minSplitSizeBytes)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (now < _cooldownUntil || now - _lastEvaluationAt < _evaluationInterval)
            {
                return _targetConnections;
            }

            _lastEvaluationAt = now;

            if (remainingBytes >= 0 && remainingBytes < minSplitSizeBytes * 2)
            {
                return _targetConnections;
            }

            if (activeWorkers < _targetConnections || currentThroughputBps <= 0)
            {
                return _targetConnections;
            }

            if (!_hasBaseline)
            {
                _baselineThroughputBps = currentThroughputBps;
                _hasBaseline = true;
                if (_targetConnections < _softMaxConnections)
                {
                    _targetConnections++;
                }

                return _targetConnections;
            }

            double ratio = currentThroughputBps / _baselineThroughputBps;
            if (ratio >= 1.08)
            {
                _baselineThroughputBps = currentThroughputBps;
                if (_targetConnections < _softMaxConnections)
                {
                    _targetConnections++;
                }
            }
            else if (ratio < 0.90)
            {
                _targetConnections = Math.Max(1, _targetConnections - 1);
                _softMaxConnections = Math.Min(_softMaxConnections, _targetConnections);
                _baselineThroughputBps = currentThroughputBps;
                _cooldownUntil = now + (_evaluationInterval * 2);
            }
            else
            {
                // Flat gain: avoid piling on extra sockets that don't increase throughput.
                _softMaxConnections = Math.Min(_softMaxConnections, _targetConnections);
                _baselineThroughputBps = Math.Max(_baselineThroughputBps, currentThroughputBps);
            }

            return _targetConnections;
        }
    }

    public TimeSpan ReportThrottleOrRejection(TimeSpan? retryAfter, int attempt)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _targetConnections = Math.Max(1, _targetConnections / 2);
            _softMaxConnections = Math.Min(_softMaxConnections, _targetConnections);
            _hasBaseline = false;
            TimeSpan backoff = ComputeBackoff(attempt, retryAfter);
            _cooldownUntil = now + backoff + _evaluationInterval;
            return backoff;
        }
    }

    public TimeSpan ReportStall(int attempt)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _targetConnections = Math.Max(1, _targetConnections - 1);
            _softMaxConnections = Math.Min(_softMaxConnections, Math.Max(1, _targetConnections));
            _hasBaseline = false;
            TimeSpan backoff = ComputeBackoff(attempt, null);
            _cooldownUntil = now + _evaluationInterval;
            return backoff;
        }
    }

    public TimeSpan ReportTransientError(int attempt)
    {
        lock (_gate)
        {
            return ComputeBackoff(attempt, null);
        }
    }

    private TimeSpan ComputeBackoff(int attempt, TimeSpan? retryAfter)
    {
        int clampedAttempt = Math.Clamp(attempt, 1, 10);
        double multiplier = Math.Pow(2, clampedAttempt - 1);
        double baseMs = Math.Min(_maxBackoff.TotalMilliseconds, _initialBackoff.TotalMilliseconds * multiplier);

        if (retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
        {
            baseMs = Math.Max(baseMs, Math.Min(_maxBackoff.TotalMilliseconds, retryAfter.Value.TotalMilliseconds));
        }

        // Jitter in [0.75, 1.25] to avoid synchronized reconnect storms.
        double jitter = 0.75 + (Random.Shared.NextDouble() * 0.50);
        return TimeSpan.FromMilliseconds(Math.Min(_maxBackoff.TotalMilliseconds, baseMs * jitter));
    }
}
