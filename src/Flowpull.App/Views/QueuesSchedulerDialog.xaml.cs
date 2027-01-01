using System.Windows;
using System.Windows.Controls;
using Flowpull.App.Services;
using Flowpull.Core;
using Flowpull.Core.Models;

namespace Flowpull.App.Views;

public partial class QueuesSchedulerDialog : Window
{
    private readonly DownloadManager _manager;
    private DownloadQueue? _selectedQueue;

    public QueuesSchedulerDialog(DownloadManager manager)
    {
        InitializeComponent();
        _manager = manager;
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this);
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async Task ReloadAsync(Guid? selectId = null)
    {
        var queues = await _manager.Store.GetAllQueuesAsync().ConfigureAwait(true);
        QueuesListBox.ItemsSource = queues;
        QueuesListBox.SelectedItem = selectId.HasValue
            ? queues.FirstOrDefault(q => q.Id == selectId.Value) ?? queues.FirstOrDefault()
            : queues.FirstOrDefault();
    }

    private void QueuesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QueuesListBox.SelectedItem is not DownloadQueue q)
        {
            return;
        }

        _selectedQueue = q;
        QueueNameTextBox.Text = q.Name;
        MaxConcurrentTextBox.Text = q.MaxConcurrentDownloads.ToString();
        ScheduleEnabledCheck.IsChecked = q.ScheduleEnabled;
        StartTimeTextBox.Text = (q.ScheduleStartTime ?? new TimeOnly(2, 0)).ToString("HH:mm");
        StopTimeTextBox.Text = (q.ScheduleStopTime ?? new TimeOnly(7, 0)).ToString("HH:mm");

        DaySun.IsChecked = q.IsDayEnabled(DayOfWeek.Sunday);
        DayMon.IsChecked = q.IsDayEnabled(DayOfWeek.Monday);
        DayTue.IsChecked = q.IsDayEnabled(DayOfWeek.Tuesday);
        DayWed.IsChecked = q.IsDayEnabled(DayOfWeek.Wednesday);
        DayThu.IsChecked = q.IsDayEnabled(DayOfWeek.Thursday);
        DayFri.IsChecked = q.IsDayEnabled(DayOfWeek.Friday);
        DaySat.IsChecked = q.IsDayEnabled(DayOfWeek.Saturday);

        StopActionCombo.SelectedIndex = q.StopAction == QueueStopAction.None ? 1 : 0;
    }

    private void NewQueue_Click(object sender, RoutedEventArgs e)
    {
        _selectedQueue = null;
        QueuesListBox.SelectedItem = null;
        QueueNameTextBox.Text = "New Queue";
        MaxConcurrentTextBox.Text = "2";
        ScheduleEnabledCheck.IsChecked = false;
        StartTimeTextBox.Text = "02:00";
        StopTimeTextBox.Text = "07:00";
    }

    private async void SaveQueue_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(QueueNameTextBox.Text))
        {
            MessageBox.Show(this, "Queue name is required.", "Queues", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(MaxConcurrentTextBox.Text.Trim(), out int maxConc) || maxConc < 1)
        {
            MessageBox.Show(this, "Max concurrent downloads must be at least 1.", "Queues", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TimeOnly.TryParse(StartTimeTextBox.Text.Trim(), out var startTime) ||
            !TimeOnly.TryParse(StopTimeTextBox.Text.Trim(), out var stopTime))
        {
            MessageBox.Show(this, "Start and Stop times must be formatted as HH:mm.", "Queues", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int mask = 0;
        if (DaySun.IsChecked == true) mask |= 1 << (int)DayOfWeek.Sunday;
        if (DayMon.IsChecked == true) mask |= 1 << (int)DayOfWeek.Monday;
        if (DayTue.IsChecked == true) mask |= 1 << (int)DayOfWeek.Tuesday;
        if (DayWed.IsChecked == true) mask |= 1 << (int)DayOfWeek.Wednesday;
        if (DayThu.IsChecked == true) mask |= 1 << (int)DayOfWeek.Thursday;
        if (DayFri.IsChecked == true) mask |= 1 << (int)DayOfWeek.Friday;
        if (DaySat.IsChecked == true) mask |= 1 << (int)DayOfWeek.Saturday;

        var action = StopActionCombo.SelectedIndex == 1 ? QueueStopAction.None : QueueStopAction.Pause;
        var updated = new DownloadQueue(
            _selectedQueue?.Id ?? Guid.NewGuid(),
            QueueNameTextBox.Text.Trim(),
            maxConc,
            _selectedQueue?.IsDefault ?? false,
            ScheduleEnabledCheck.IsChecked == true,
            startTime,
            stopTime,
            mask,
            action,
            _selectedQueue?.IsManuallyStopped ?? false);

        await _manager.Store.UpsertQueueAsync(updated).ConfigureAwait(true);
        await ReloadAsync(updated.Id).ConfigureAwait(true);
    }

    private async void DeleteQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedQueue is null || _selectedQueue.IsDefault)
        {
            return;
        }

        await _manager.DeleteQueueAsync(_selectedQueue.Id).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    private async void StartNow_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedQueue is not null)
        {
            await _manager.StartQueueAsync(_selectedQueue.Id).ConfigureAwait(true);
        }
    }

    private async void StopNow_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedQueue is not null)
        {
            await _manager.StopQueueAsync(_selectedQueue.Id).ConfigureAwait(true);
        }
    }
}
