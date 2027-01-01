namespace Flowpull.Core.Scheduling;

/// <summary>
/// Control contract used by <see cref="QueueScheduler"/> to start and stop queues.
/// </summary>
public interface IDownloadQueueController
{
    Task StartQueueAsync(Guid queueId, bool triggeredBySchedule = false, CancellationToken cancellationToken = default);
    Task StopQueueAsync(Guid queueId, bool triggeredBySchedule = false, CancellationToken cancellationToken = default);
}
