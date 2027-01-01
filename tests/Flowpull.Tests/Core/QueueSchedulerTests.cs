using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Core.Scheduling;

namespace Flowpull.Tests.Core;

public sealed class QueueSchedulerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public QueueSchedulerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FlowpullSchedTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "sched.db");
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
    public async Task SameDayWindow_TriggersStartOnEntryAndStopOnExit()
    {
        await using var store = new FlowpullDbStore(_dbPath, _tempDir);
        await store.InitializeAsync();
        var queue = new DownloadQueue(
            Guid.NewGuid(), "Night", 2, false,
            ScheduleEnabled: true,
            ScheduleStartTime: new TimeOnly(2, 0),
            ScheduleStopTime: new TimeOnly(7, 0));
        await store.UpsertQueueAsync(queue);

        var time = new FakeTimeProvider(new DateTimeOffset(2027, 1, 4, 1, 59, 0, TimeSpan.Zero));
        var controller = new RecordingQueueController();
        await using var scheduler = new QueueScheduler(store, controller, time);

        await scheduler.EvaluateOnceAsync();
        Assert.Empty(controller.Started);
        Assert.Empty(controller.Stopped);

        time.SetLocalNow(new DateTimeOffset(2027, 1, 4, 2, 0, 0, TimeSpan.Zero));
        await scheduler.EvaluateOnceAsync();
        Assert.Equal([queue.Id], controller.Started);
        Assert.Empty(controller.Stopped);

        time.SetLocalNow(new DateTimeOffset(2027, 1, 4, 7, 0, 0, TimeSpan.Zero));
        await scheduler.EvaluateOnceAsync();
        Assert.Equal([queue.Id], controller.Stopped);
    }

    [Fact]
    public void OvernightWindow_StaysActiveAcrossMidnightAndRespectsDayMask()
    {
        // Only Monday enabled (DayOfWeek.Monday = 1).
        var queue = new DownloadQueue(
            Guid.NewGuid(), "Overnight", 2, false,
            ScheduleEnabled: true,
            ScheduleStartTime: new TimeOnly(23, 0),
            ScheduleStopTime: new TimeOnly(4, 0),
            ScheduleDaysMask: 1 << (int)DayOfWeek.Monday);

        // Monday 23:30 -> active
        Assert.True(QueueScheduler.IsWindowActive(queue, new DateTimeOffset(2027, 1, 4, 23, 30, 0, TimeSpan.Zero)));
        // Tuesday 02:30 -> still active (Monday night window)
        Assert.True(QueueScheduler.IsWindowActive(queue, new DateTimeOffset(2027, 1, 5, 2, 30, 0, TimeSpan.Zero)));
        // Tuesday 04:00 -> inactive
        Assert.False(QueueScheduler.IsWindowActive(queue, new DateTimeOffset(2027, 1, 5, 4, 0, 0, TimeSpan.Zero)));
        // Tuesday 23:30 -> inactive (Tuesday not enabled)
        Assert.False(QueueScheduler.IsWindowActive(queue, new DateTimeOffset(2027, 1, 5, 23, 30, 0, TimeSpan.Zero)));
    }

    private sealed class FakeTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void SetLocalNow(DateTimeOffset value) => _now = value;
    }

    private sealed class RecordingQueueController : IDownloadQueueController
    {
        public List<Guid> Started { get; } = [];
        public List<Guid> Stopped { get; } = [];

        public Task StartQueueAsync(Guid queueId, bool triggeredBySchedule = false, CancellationToken cancellationToken = default)
        {
            Started.Add(queueId);
            return Task.CompletedTask;
        }

        public Task StopQueueAsync(Guid queueId, bool triggeredBySchedule = false, CancellationToken cancellationToken = default)
        {
            Stopped.Add(queueId);
            return Task.CompletedTask;
        }
    }
}
