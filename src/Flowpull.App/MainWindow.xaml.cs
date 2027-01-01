using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Flowpull.App.Services;
using Flowpull.App.ViewModels;
using Flowpull.App.Views;
using Flowpull.Core;
using Flowpull.Core.Models;
using Flowpull.Core.Parsing;
using Flowpull.Core.Verification;
using Flowpull.Engine.Models;

namespace Flowpull.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ClipboardMonitorService _clipboardMonitor = new();
    private readonly Dictionary<Guid, DownloadProgressWindow> _progressWindows = [];
    private DownloadItemViewModel? _observedSelectedItem;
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

    public async ValueTask<LinkRefreshResult?> PromptLinkRefreshAsync(LinkRefreshRequest request, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<LinkRefreshResult?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetResult(null);
                return;
            }

            var dlg = new RefreshLinkDialog(request);
            AttachOwnerSafely(dlg);

            using var reg = cancellationToken.Register(() =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        if (dlg.IsLoaded)
                        {
                            dlg.Close();
                        }
                    }
                    catch
                    {
                    }
                });
            });

            dlg.Topmost = true;
            bool? ok = dlg.ShowDialog();
            tcs.TrySetResult(ok == true ? dlg.Result : null);
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    public async ValueTask<CredentialsPromptResult?> PromptSiteCredentialsAsync(CredentialsRequestContext context, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<CredentialsPromptResult?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetResult(null);
                return;
            }

            var dlg = new SiteLoginPromptDialog(context);
            AttachOwnerSafely(dlg);

            using var reg = cancellationToken.Register(() =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        if (dlg.IsLoaded)
                        {
                            dlg.Close();
                        }
                    }
                    catch
                    {
                    }
                });
            });

            dlg.Topmost = true;
            bool? ok = dlg.ShowDialog();
            tcs.TrySetResult(ok == true ? dlg.Result : null);
        });

        return await tcs.Task.ConfigureAwait(false);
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

        if (_observedSelectedItem is not null)
        {
            _observedSelectedItem.PropertyChanged -= OnSelectedDownloadPropertyChanged;
            _observedSelectedItem = null;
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

    private void SiteLogins_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SiteLoginsDialog(_vm.Manager.Store) { Owner = this };
        dlg.ShowDialog();
    }

    private void DownloadsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_observedSelectedItem is not null)
        {
            _observedSelectedItem.PropertyChanged -= OnSelectedDownloadPropertyChanged;
        }

        _observedSelectedItem = _vm.SelectedDownload;
        if (_observedSelectedItem is not null)
        {
            _observedSelectedItem.PropertyChanged += OnSelectedDownloadPropertyChanged;
        }

        SyncInspectorChecksumUi(_observedSelectedItem);
    }

    private void OnSelectedDownloadPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadItemViewModel.ChecksumStatus)
            or nameof(DownloadItemViewModel.ExpectedChecksum)
            or nameof(DownloadItemViewModel.ComputedChecksum))
        {
            UpdateChecksumBadgeStyle(_observedSelectedItem?.ChecksumStatus ?? ChecksumStatus.None);
            if (e.PropertyName == nameof(DownloadItemViewModel.ExpectedChecksum) && !InspectorChecksumBox.IsKeyboardFocusWithin)
            {
                InspectorChecksumBox.Text = _observedSelectedItem?.ExpectedChecksum ?? string.Empty;
            }
        }
    }

    private void SyncInspectorChecksumUi(DownloadItemViewModel? item)
    {
        if (InspectorChecksumBox is null)
        {
            return;
        }

        InspectorChecksumBox.Text = item?.ExpectedChecksum ?? string.Empty;
        InspectorChecksumStatusText.Text = string.Empty;
        InspectorChecksumStatusText.Visibility = Visibility.Collapsed;
        UpdateChecksumBadgeStyle(item?.ChecksumStatus ?? ChecksumStatus.None);
    }

    private void UpdateChecksumBadgeStyle(ChecksumStatus status)
    {
        if (ChecksumBadgeBorder is null || ChecksumBadgeTextBlock is null)
        {
            return;
        }

        switch (status)
        {
            case ChecksumStatus.Verified:
                ChecksumBadgeBorder.SetResourceReference(Border.BackgroundProperty, "SuccessSoftBrush");
                ChecksumBadgeBorder.SetResourceReference(Border.BorderBrushProperty, "SuccessBrush");
                ChecksumBadgeTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
                break;
            case ChecksumStatus.Mismatch:
            case ChecksumStatus.Error:
            case ChecksumStatus.FileMissing:
                ChecksumBadgeBorder.SetResourceReference(Border.BackgroundProperty, "DangerSoftBrush");
                ChecksumBadgeBorder.SetResourceReference(Border.BorderBrushProperty, "DangerBrush");
                ChecksumBadgeTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                break;
            case ChecksumStatus.Verifying:
                ChecksumBadgeBorder.SetResourceReference(Border.BackgroundProperty, "InfoSoftBrush");
                ChecksumBadgeBorder.SetResourceReference(Border.BorderBrushProperty, "InfoBrush");
                ChecksumBadgeTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "InfoBrush");
                break;
            default:
                ChecksumBadgeBorder.SetResourceReference(Border.BackgroundProperty, "CardElevatedBrush");
                ChecksumBadgeBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
                ChecksumBadgeTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                break;
        }
    }

    private async void InspectorRefreshLink_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedDownload is not null)
        {
            await OpenRefreshLinkForItemAsync(_vm.SelectedDownload).ConfigureAwait(true);
        }
    }

    private async void CtxRefreshLink_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault() ?? _vm.SelectedDownload;
        if (item is not null)
        {
            await OpenRefreshLinkForItemAsync(item).ConfigureAwait(true);
        }
    }

    private async Task OpenRefreshLinkForItemAsync(DownloadItemViewModel item)
    {
        try
        {
            if (item.IsCompleted)
            {
                MessageBox.Show(this, "This download is already completed.", "Refresh Download Link", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var currentUri))
            {
                return;
            }

            var req = new LinkRefreshRequest(item.Id, item.FileName, currentUri, 0, item.DownloadedBytes, item.TotalBytes);
            var dlg = new RefreshLinkDialog(req);
            AttachOwnerSafely(dlg);
            if (dlg.ShowDialog() == true && dlg.Result is not null)
            {
                await _vm.Manager.RefreshDownloadLinkAsync(item.Id, dlg.Result.Url, dlg.Result.Headers, autoResume: true)
                    .ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("RefreshLink", ex.Message, ex);
            MessageBox.Show(this, $"Could not refresh link: {ex.Message}", "Refresh Download Link", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CtxVerifyChecksum_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedItems().FirstOrDefault();
        if (item is null)
        {
            return;
        }

        _vm.SelectedDownload = item;
        _vm.IsDetailsPaneVisible = true;
        InspectorChecksumBox.Focus();
        InspectorChecksumBox.SelectAll();
    }

    private async void InspectorVerifyChecksum_Click(object sender, RoutedEventArgs e)
    {
        var item = _vm.SelectedDownload;
        if (item is null)
        {
            return;
        }

        string raw = InspectorChecksumBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            await _vm.Manager.UpdateExpectedChecksumAsync(item.Id, null).ConfigureAwait(true);
            InspectorChecksumStatusText.Text = "Expected checksum cleared.";
            InspectorChecksumStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            InspectorChecksumStatusText.Visibility = Visibility.Visible;
            return;
        }

        if (!ChecksumVerifier.TryParseExpectedChecksum(raw, out _, out string canonical, out _, out string? parseError))
        {
            InspectorChecksumStatusText.Text = parseError ?? "Invalid checksum.";
            InspectorChecksumStatusText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            InspectorChecksumStatusText.Visibility = Visibility.Visible;
            return;
        }

        InspectorChecksumBox.Text = canonical;
        if (item.IsCompleted)
        {
            var result = await _vm.Manager.VerifyDownloadChecksumAsync(item.Id, canonical).ConfigureAwait(true);
            InspectorChecksumStatusText.Text = result.Message ?? result.Status.ToString();
            InspectorChecksumStatusText.SetResourceReference(
                TextBlock.ForegroundProperty,
                result.Status == ChecksumStatus.Verified ? "SuccessBrush" : "DangerBrush");
            InspectorChecksumStatusText.Visibility = Visibility.Visible;
        }
        else
        {
            await _vm.Manager.UpdateExpectedChecksumAsync(item.Id, canonical).ConfigureAwait(true);
            InspectorChecksumStatusText.Text = "Saved. File will be verified automatically upon completion.";
            InspectorChecksumStatusText.SetResourceReference(TextBlock.ForegroundProperty, "InfoBrush");
            InspectorChecksumStatusText.Visibility = Visibility.Visible;
        }
    }

    private void CopyComputedChecksum_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.SelectedDownload?.ComputedChecksum))
        {
            try
            {
                Clipboard.SetText(_vm.SelectedDownload.ComputedChecksum);
            }
            catch
            {
            }
        }
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (HasDroppableLinkPayload(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            DropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            DropOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        var urls = ExtractDroppedUrls(e.Data);
        if (urls.Count == 0)
        {
            return;
        }

        e.Handled = true;
        if (urls.Count == 1)
        {
            ShowAddDownloadDialog(urls[0]);
        }
        else
        {
            var dlg = new BatchImportDialog(_vm.Manager, urls) { Owner = this };
            dlg.ShowDialog();
        }
    }

    private static bool HasDroppableLinkPayload(IDataObject data)
    {
        return data.GetDataPresent("UniformResourceLocatorW")
               || data.GetDataPresent("UniformResourceLocator")
               || data.GetDataPresent(DataFormats.Html)
               || data.GetDataPresent(DataFormats.UnicodeText)
               || data.GetDataPresent(DataFormats.Text)
               || data.GetDataPresent(DataFormats.FileDrop);
    }

    private static IReadOnlyList<Uri> ExtractDroppedUrls(IDataObject data)
    {
        var results = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUri(Uri uri)
        {
            if (seen.Add(uri.AbsoluteUri))
            {
                results.Add(uri);
            }
        }

        string? locator = TryReadDataAsString(data, "UniformResourceLocatorW")
            ?? TryReadDataAsString(data, "UniformResourceLocator");
        string? html = data.GetDataPresent(DataFormats.Html) ? data.GetData(DataFormats.Html) as string : null;
        string? text = data.GetDataPresent(DataFormats.UnicodeText)
            ? data.GetData(DataFormats.UnicodeText) as string
            : (data.GetDataPresent(DataFormats.Text) ? data.GetData(DataFormats.Text) as string : null);

        foreach (var uri in DragDropUrlParser.ExtractUrls(text, html, locator))
        {
            AddUri(uri);
        }

        if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (string file in files)
            {
                if (!file.EndsWith(".url", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                {
                    continue;
                }

                try
                {
                    string content = File.ReadAllText(file);
                    var uri = DragDropUrlParser.ExtractUrlFromShortcutContent(content);
                    if (uri is not null)
                    {
                        AddUri(uri);
                    }
                }
                catch
                {
                }
            }
        }

        return results;
    }

    private static string? TryReadDataAsString(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format))
        {
            return null;
        }

        try
        {
            object? raw = data.GetData(format);
            if (raw is string s)
            {
                return s;
            }

            if (raw is MemoryStream ms)
            {
                byte[] bytes = ms.ToArray();
                return format.EndsWith('W')
                    ? System.Text.Encoding.Unicode.GetString(bytes)
                    : System.Text.Encoding.ASCII.GetString(bytes);
            }
        }
        catch
        {
        }

        return null;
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
