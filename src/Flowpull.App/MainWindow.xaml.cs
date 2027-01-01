using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Flowpull.App.Services;
using Flowpull.App.ViewModels;
using Flowpull.App.Views;
using Flowpull.Core.Models;

namespace Flowpull.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ClipboardMonitorService _clipboardMonitor = new();
    private readonly Dictionary<Guid, DownloadProgressWindow> _progressWindows = [];
    private bool _allowRealClose;
    private bool _deferredCloseRequested;

    public Action? RequestCleanExitCallback { get; set; }

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
        DataContext = viewModel;
        Icon = BrandIconGenerator.CreateWindowIcon();

        _vm.SpeedGraphUpdated = (samples, peak) => RibbonSparkline.UpdateSamples(samples, peak);
        _vm.OpenProgressWindowRequested = ShowProgressWindow;
        _vm.OpenAddDialogRequested = url => ShowAddDownloadDialog(url);
        _vm.ClipboardSettingChanged = enabled =>
        {
            _clipboardMonitor.IsEnabled = enabled;
            _clipboardMonitor.AllowedExtensions = _vm.Settings.ClipboardExtensions;
        };

        _clipboardMonitor.UrlsDetected += (_, urls) =>
        {
            Dispatcher.BeginInvoke(() => _vm.NotifyClipboardUrlDetected(urls));
        };

        SourceInitialized += (_, _) =>
        {
            DarkTitleBarHelper.Apply(this, _vm.IsDarkTheme);
            _clipboardMonitor.AllowedExtensions = _vm.Settings.ClipboardExtensions;
            _clipboardMonitor.IsEnabled = _vm.ClipboardMonitorEnabled;
            _clipboardMonitor.Attach(this);
        };
    }

    public void PrepareForExplicitExit() => _allowRealClose = true;

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Focus();
    }

    public void ShowAddDownloadDialog(Uri? prefillUrl = null) =>
        ShowAddDownloadDialog(prefillUrl is not null ? new AddDownloadPrefill(prefillUrl) : null, modeless: false);

    public void ShowAddDownloadDialog(AddDownloadPrefill? prefill, bool modeless = false)
    {
        if (modeless)
        {
            var dlg = new AddDownloadDialog(_vm.Manager, prefill) { IsModeless = true };
            dlg.DownloadAdded += MaybeOpenProgressWindow;
            AttachOwnerSafely(dlg);
            dlg.Show();
            dlg.Topmost = true;
            dlg.Activate();
            dlg.Topmost = false;
            return;
        }

        RestoreFromTray();
        var modal = new AddDownloadDialog(_vm.Manager, prefill) { Owner = this };
        if (modal.ShowDialog() == true && modal.CreatedJob is not null)
        {
            MaybeOpenProgressWindow(modal.CreatedJob);
        }
    }

    private void MaybeOpenProgressWindow(DownloadJob job)
    {
        if (_vm.Settings.ShowProgressDialogOnStart && job.Status != DownloadStatus.Paused)
        {
            Dispatcher.BeginInvoke(() =>
            {
                var item = _vm.Downloads.FirstOrDefault(d => d.Id == job.Id);
                if (item is not null)
                {
                    ShowProgressWindow(item);
                }
            });
        }
    }

    private void AttachOwnerSafely(Window dialog)
    {
        if (IsLoaded && IsVisible && WindowState != WindowState.Minimized)
        {
            dialog.Owner = this;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.Owner = null;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.ShowInTaskbar = true;
        }
    }

    public void ShowProgressWindow(DownloadItemViewModel item)
    {
        if (_progressWindows.TryGetValue(item.Id, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var win = new DownloadProgressWindow(_vm.Manager, item);
        AttachOwnerSafely(win);
        _progressWindows[item.Id] = win;
        win.Closed += (_, _) => _progressWindows.Remove(item.Id);
        win.Show();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose && _vm.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (!_allowRealClose && !_deferredCloseRequested && RequestCleanExitCallback is not null)
        {
            _deferredCloseRequested = true;
            e.Cancel = true;
            RequestCleanExitCallback.Invoke();
            return;
        }

        _clipboardMonitor.Dispose();
        foreach (var win in _progressWindows.Values.ToList())
        {
            win.Close();
        }

        base.OnClosing(e);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.N && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            ShowAddDownloadDialog();
            e.Handled = true;
        }
    }

    private IReadOnlyList<DownloadItemViewModel> GetSelectedItems() =>
        DownloadsGrid.SelectedItems.OfType<DownloadItemViewModel>().ToList();

    private void SidebarFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SidebarFilterItem item })
        {
            _vm.SelectedFilter = item;
        }
    }

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e) =>
        _vm.IsSidebarCollapsed = !_vm.IsSidebarCollapsed;

    private void ToggleDensity_Click(object sender, RoutedEventArgs e) =>
        _vm.IsCompactRows = !_vm.IsCompactRows;

    private void ToggleDetailsPane_Click(object sender, RoutedEventArgs e) =>
        _vm.IsDetailsPaneVisible = !_vm.IsDetailsPaneVisible;

    private void ToggleTheme_Click(object sender, RoutedEventArgs e) =>
        _vm.IsDarkTheme = !_vm.IsDarkTheme;

    private void ToggleClipboard_Click(object sender, RoutedEventArgs e) =>
        _vm.ClipboardMonitorEnabled = !_vm.ClipboardMonitorEnabled;

    private void CycleSpeedLimit_Click(object sender, RoutedEventArgs e) =>
        _vm.CycleSpeedLimitPreset();

    private void AddUrl_Click(object sender, RoutedEventArgs e) => ShowAddDownloadDialog();

    private void BatchImport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new BatchImportDialog(_vm.Manager) { Owner = this };
        dlg.ShowDialog();
    }

    private async void ResumeSelected_Click(object sender, RoutedEventArgs e) =>
        await _vm.ResumeSelectedAsync(GetSelectedItems());

    private async void PauseSelected_Click(object sender, RoutedEventArgs e) =>
        await _vm.PauseSelectedAsync(GetSelectedItems());

    private async void PauseAll_Click(object sender, RoutedEventArgs e) =>
        await _vm.Manager.PauseAllAsync();

    private async void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        if (items.Count > 0)
        {
            await _vm.RemoveSelectedAsync(items, deleteFiles: false);
        }
    }

    private async void ClearCompleted_Click(object sender, RoutedEventArgs e) =>
        await _vm.ClearCompletedAsync();

    private async void RowPauseResume_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DownloadItemViewModel item })
        {
            if (item.CanPause)
            {
                await _vm.Manager.PauseAsync(item.Id);
            }
            else if (item.CanResume)
            {
                await _vm.Manager.StartOrResumeAsync(item.Id);
            }
        }
    }

    private void RowOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DownloadItemViewModel item })
        {
            MainViewModel.OpenFolder(item.DestinationPath);
        }
    }

    private void OpenSelectedDetailsWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedDownload is not null)
        {
            ShowProgressWindow(_vm.SelectedDownload);
        }
    }

    private async void CtxRemoveDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = GetSelectedItems();
        if (items.Count == 0)
        {
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Remove {items.Count} selected download(s) and delete their files from disk?",
            "Confirm Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm == MessageBoxResult.Yes)
        {
            await _vm.RemoveSelectedAsync(items, deleteFiles: true);
        }
    }

    private void CtxShowProgress_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is not null)
        {
            ShowProgressWindow(item);
        }
    }

    private void CtxOpenFile_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is not null)
        {
            MainViewModel.OpenFile(item.DestinationPath);
        }
    }

    private void CtxOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is not null)
        {
            MainViewModel.OpenFolder(item.DestinationPath);
        }
    }

    private void CtxCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault() ?? _vm.SelectedDownload;
        if (item is not null)
        {
            try
            {
                Clipboard.SetText(item.Url);
            }
            catch
            {
            }
        }
    }

    private void DownloadsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is null)
        {
            return;
        }

        if (item.IsCompleted)
        {
            MainViewModel.OpenFile(item.DestinationPath);
        }
        else
        {
            ShowProgressWindow(item);
        }
    }

    private void ProxyRules_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ProxyRulesDialog(_vm.Manager.Store) { Owner = this };
        dlg.ShowDialog();
    }

    private async void DownloadsContextMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        try
        {
            var selected = GetSelectedItems();
            MoveToQueueMenuItem.Items.Clear();
            var queues = await _vm.Manager.Store.GetAllQueuesAsync().ConfigureAwait(true);
            foreach (var queue in queues)
            {
                var mi = new MenuItem
                {
                    Header = queue.Name,
                    IsEnabled = selected.Count > 0,
                    Tag = queue.Id
                };
                mi.Click += async (_, _) =>
                {
                    try
                    {
                        foreach (var item in GetSelectedItems())
                        {
                            await _vm.Manager.MoveDownloadToQueueAsync(item.Id, queue.Id).ConfigureAwait(true);
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("MoveToQueue", ex.Message, ex);
                    }
                };
                MoveToQueueMenuItem.Items.Add(mi);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ContextMenu", "Failed to populate queues menu.", ex);
        }
    }

    private async void CtxRestart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            foreach (var item in GetSelectedItems())
            {
                await _vm.Manager.RestartDownloadAsync(item.Id).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Restart", ex.Message, ex);
            MessageBox.Show(this, $"Failed to restart download: {ex.Message}", "Flowpull", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void CtxSetSpeedLimit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !long.TryParse(tag, out long bps))
        {
            return;
        }

        try
        {
            foreach (var item in GetSelectedItems())
            {
                await _vm.Manager.UpdatePerDownloadRateLimitAsync(item.Id, bps).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("SpeedLimit", ex.Message, ex);
        }
    }

    private async void Queues_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new QueuesSchedulerDialog(_vm.Manager) { Owner = this };
            dlg.ShowDialog();
            await _vm.ReloadSidebarAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Queues", ex.Message, ex);
        }
    }

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_vm) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            await _vm.ReloadSettingsAsync();
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e) =>
        await _vm.InstallAvailableUpdateAsync();

    private void OpenReleaseNotes_Click(object sender, RoutedEventArgs e) =>
        _vm.OpenUpdateReleasePage();

    private void DismissUpdateBanner_Click(object sender, RoutedEventArgs e) =>
        _vm.DismissUpdateBanner();

    private async void ClipboardDownload_Click(object sender, RoutedEventArgs e) =>
        await _vm.AcceptClipboardBannerDirectAsync();

    private void ClipboardOpenDialog_Click(object sender, RoutedEventArgs e)
    {
        var url = _vm.PendingClipboardUrl;
        _vm.DismissClipboardBanner();
        ShowAddDownloadDialog(url);
    }

    private void ClipboardDismiss_Click(object sender, RoutedEventArgs e) =>
        _vm.DismissClipboardBanner();
}
