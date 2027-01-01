using Flowpull.Core.Models;
using Flowpull.Core.Persistence;

namespace Flowpull.Core.Scheduling;

/// <summary>
/// Evaluates queue start/stop schedules (including overnight windows and day masks).
/// </summary>
public sealed class QueueScheduler : IAsyncDisposable
{
    private readonly FlowpullDbStore _store;
    private readonly IDownloadQueueController _controller;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<Guid, bool> _lastActiveState = [];
    private readonly SemaphoreSlim _evalGate = new(1, 1);

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public QueueScheduler(
        FlowpullDbStore store,
        IDownloadQueueController controller,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static bool IsWindowActive(DownloadQueue queue, DateTimeOffset localNow)
    {
        if (!queue.ScheduleEnabled || !queue.ScheduleStartTime.HasValue || !queue.ScheduleStopTime.HasValue)
        {
            return false;
        }

        TimeOnly start = queue.ScheduleStartTime.Value;
        TimeOnly stop = queue.ScheduleStopTime.Value;
        TimeOnly nowTime = TimeOnly.FromDateTime(localNow.DateTime);
        DayOfWeek today = localNow.DayOfWeek;

        if (start == stop)
        {
            return queue.IsDayEnabled(today);
        }

        if (start < stop)
        {
            // Same-day window (e.g. 02:00 - 07:00)
            return queue.IsDayEnabled(today) && nowTime >= start && nowTime < stop;
        }

        // Overnight wrap-around window (e.g. 23:00 - 04:00)
        if (nowTime >= start)
        {
            return queue.IsDayEnabled(today);
        }

        if (nowTime < stop)
        {
            DayOfWeek yesterday = (DayOfWeek)(((int)today + 6) % 7);
            return queue.IsDayEnabled(yesterday);
        }

        return false;
    }

    public void Start(TimeSpan? pollInterval = null)
    {
        if (_loopTask is not null)
        {
            return;
        }

        TimeSpan interval = pollInterval.HasValue && pollInterval.Value > TimeSpan.Zero
            ? pollInterval.Value
            : TimeSpan.FromSeconds(15);

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            try
            {
                await EvaluateOnceAsync(token).ConfigureAwait(false);
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    await EvaluateOnceAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    public async Task EvaluateOnceAsync(CancellationToken cancellationToken = default)
    {
        await _evalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset localNow = _timeProvider.GetLocalNow();
            IReadOnlyList<DownloadQueue> queues = await _store.GetAllQueuesAsync(cancellationToken).ConfigureAwait(false);

            var presentIds = new HashSet<Guid>();
            foreach (var queue in queues)
            {
                presentIds.Add(queue.Id);
                if (!queue.ScheduleEnabled)
                {
                    _lastActiveState.Remove(queue.Id);
                    continue;
                }

                bool isActive = IsWindowActive(queue, localNow);
                bool wasActive = _lastActiveState.TryGetValue(queue.Id, out bool prev) && prev;
                _lastActiveState[queue.Id] = isActive;

                if (isActive && !wasActive)
                {
                    await _controller.StartQueueAsync(queue.Id, triggeredBySchedule: true, cancellationToken).ConfigureAwait(false);
                }
                else if (!isActive && wasActive && queue.StopAction == QueueStopAction.Pause)
                {
                    await _controller.StopQueueAsync(queue.Id, triggeredBySchedule: true, cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (Guid staleId in _lastActiveState.Keys.Where(id => !presentIds.Contains(id)).ToList())
            {
                _lastActiveState.Remove(staleId);
            }
        }
        finally
        {
            _evalGate.Release();
        }
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var loop = _loopTask;
        _cts = null;
        _loopTask = null;

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            if (loop is not null)
            {
                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            cts.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _evalGate.Dispose();
    }
}
