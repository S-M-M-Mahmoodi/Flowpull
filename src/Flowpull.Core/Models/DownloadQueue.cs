namespace Flowpull.Core.Models;

/// <summary>
/// Download queue with concurrency limit and optional start/stop time schedule.
/// </summary>
public sealed record DownloadQueue(
    Guid Id,
    string Name,
    int MaxConcurrentDownloads,
    bool IsDefault = false,
    bool ScheduleEnabled = false,
    TimeOnly? ScheduleStartTime = null,
    TimeOnly? ScheduleStopTime = null,
    int ScheduleDaysMask = 0b1111111,
    QueueStopAction StopAction = QueueStopAction.Pause,
    bool IsManuallyStopped = false)
{
    /// <summary>
    /// Bit mask covering all seven days (bit 0 = Sunday .. bit 6 = Saturday).
    /// </summary>
    public const int AllDaysMask = 0b1111111;

    public int EffectiveMaxConcurrentDownloads => Math.Max(1, MaxConcurrentDownloads);

    public bool IsDayEnabled(DayOfWeek day) => (ScheduleDaysMask & (1 << (int)day)) != 0;
}
