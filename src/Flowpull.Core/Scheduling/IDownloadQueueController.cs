namespace Flowpull.Core.Scheduling;

/// <summary>
/// Control contract used by <see cref="QueueScheduler"/> to start and stop queues.
/// </summary>
public interface IDownloadQueueController
{
    Task StartQueueAsync(Guid queueId, CancellationToken cancellationToken = default);
    Task StopQueueAsync(Guid queueId, CancellationToken cancellationToken = default);
}
