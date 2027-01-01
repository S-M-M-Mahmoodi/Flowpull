using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Data;
using System.Windows.Threading;
using Flowpull.App.Services;
using Flowpull.Core;
using Flowpull.Core.Models;
using Flowpull.Core.Updates;
using Flowpull.Engine.Models;

namespace Flowpull.App.ViewModels;

public sealed class SpeedPresetOption(string label, long bytesPerSecond)
{
    public string Label { get; } = label;
    public long BytesPerSecond { get; } = bytesPerSecond;
    public override string ToString() => Label;
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    public const int GraphSampleCount = 60;

    private readonly DownloadManager _manager;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _graphTimer;
    private readonly IGitHubReleaseUpdater _updater;
    private readonly bool _ownsUpdater;
    private readonly Dictionary<Guid, DownloadItemViewModel> _itemMap = [];
    private readonly Dictionary<Guid, string> _categoryNames = [];
    private readonly Dictionary<Guid, string> _queueNames = [];
    private readonly double[] _speedRing = new double[GraphSampleCount];

    private string _searchText = string.Empty;
    private SidebarFilterItem? _selectedFilter;
    private DownloadItemViewModel? _selectedDownload;
    private double _aggregateSpeedBps;
    private double _peakSpeedBps;
    private bool _clipboardMonitorEnabled = true;
    private SpeedPresetOption _selectedSpeedPreset;
    private Uri? _pendingClipboardUrl;
    private bool _hasPendingClipboardUrl;
    private bool _isCompactRows;
    private bool _isDetailsPaneVisible = true;
    private bool _isDarkTheme = true;
    private bool _isSidebarCollapsed;
    private string _freeDiskSpaceText = string.Empty;
    private string _activeQueueSummary = "All queues idle";
    private AppSettings _settings = new();
    private UpdateCheckResult? _latestUpdate;
    private bool _isCheckingForUpdates;
    private bool _isInstallingUpdate;
    private bool _hasUpdateAvailable;
    private bool _showUpdateBanner;
    private string _updateStatusText = "Ready to check GitHub Releases.";
    private string _updateProgressText = string.Empty;
    private string _updateBannerTitle = string.Empty;
    private string _updateBannerSubtitle = string.Empty;
    private string _updateReleaseNotes = string.Empty;

    public MainViewModel(DownloadManager manager, Dispatcher dispatcher, IGitHubReleaseUpdater? updater = null)
    {
        _manager = manager;
        _dispatcher = dispatcher;
        if (updater is not null)
        {
            _updater = updater;
            _ownsUpdater = false;
        }
        else
        {
            _updater = new GitHubReleaseUpdater();
            _ownsUpdater = true;
        }

        SpeedPresets =
        [
            new("Limit Off", 0),
            new("512 KB/s", 512 * 1024),
            new("1 MB/s", 1024 * 1024),
            new("2 MB/s", 2 * 1024 * 1024),
            new("5 MB/s", 5 * 1024 * 1024),
            new("10 MB/s", 10 * 1024 * 1024)
        ];
        _selectedSpeedPreset = SpeedPresets[0];

        DownloadsView = CollectionViewSource.GetDefaultView(Downloads);
        DownloadsView.Filter = FilterDownload;
        DownloadsView.SortDescriptions.Add(new SortDescription(nameof(DownloadItemViewModel.CreatedUtc), ListSortDirection.Descending));

        _manager.JobAdded += OnManagerJobAdded;
        _manager.JobUpdated += OnManagerJobUpdated;
        _manager.JobRemoved += OnManagerJobRemoved;
        _manager.ProgressUpdated += OnManagerProgressUpdated;
        _manager.AggregateSpeedUpdated += OnManagerAggregateSpeedUpdated;

        _graphTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => OnGraphTick(), _dispatcher);
        _graphTimer.Start();
    }

    public DownloadManager Manager => _manager;
    public ObservableCollection<DownloadItemViewModel> Downloads { get; } = [];
    public ICollectionView DownloadsView { get; }
    public ObservableCollection<SidebarFilterItem> PrimaryFilters { get; } = [];
    public ObservableCollection<SidebarFilterItem> CategoryFilters { get; } = [];
    public ObservableCollection<SidebarFilterItem> QueueFilters { get; } = [];
    public IReadOnlyList<SpeedPresetOption> SpeedPresets { get; }

    public Action<IReadOnlyList<double>, double>? SpeedGraphUpdated { get; set; }
    public Action<string>? TooltipUpdated { get; set; }
    public Action<DownloadItemViewModel>? OpenProgressWindowRequested { get; set; }
    public Action<Uri?>? OpenAddDialogRequested { get; set; }
    public Action<bool>? ClipboardSettingChanged { get; set; }
    public Action? RequestRestartForUpdateCallback { get; set; }

    public string CurrentVersionText => $"v{_updater.CurrentVersion}";
    public string DetectedInstallFlavorText =>
        _updater.DetectInstallFlavor(AppContext.BaseDirectory) == FlowpullInstallFlavor.Standalone
            ? "Standalone"
            : "Framework-Dependent";

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set
        {
            if (SetProperty(ref _isCheckingForUpdates, value))
            {
                OnPropertyChanged(nameof(CanCheckForUpdates));
                OnPropertyChanged(nameof(CanInstallUpdate));
            }
        }
    }

    public bool IsInstallingUpdate
    {
        get => _isInstallingUpdate;
        private set
        {
            if (SetProperty(ref _isInstallingUpdate, value))
            {
                OnPropertyChanged(nameof(CanCheckForUpdates));
                OnPropertyChanged(nameof(CanInstallUpdate));
            }
        }
    }

    public bool HasUpdateAvailable
    {
        get => _hasUpdateAvailable;
        private set
        {
            if (SetProperty(ref _hasUpdateAvailable, value))
            {
                OnPropertyChanged(nameof(CanInstallUpdate));
                OnPropertyChanged(nameof(UpdateInstallButtonText));
            }
        }
    }

    public bool ShowUpdateBanner
    {
        get => _showUpdateBanner;
        private set => SetProperty(ref _showUpdateBanner, value);
    }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetProperty(ref _updateStatusText, value);
    }

    public string UpdateProgressText
    {
        get => _updateProgressText;
        private set
        {
            if (SetProperty(ref _updateProgressText, value))
            {
                OnPropertyChanged(nameof(HasUpdateProgress));
            }
        }
    }

    public bool HasUpdateProgress => !string.IsNullOrWhiteSpace(_updateProgressText);

    public string UpdateBannerTitle
    {
        get => _updateBannerTitle;
        private set => SetProperty(ref _updateBannerTitle, value);
    }

    public string UpdateBannerSubtitle
    {
        get => _updateBannerSubtitle;
        private set => SetProperty(ref _updateBannerSubtitle, value);
    }

    public string UpdateReleaseNotes
    {
        get => _updateReleaseNotes;
        private set
        {
            if (SetProperty(ref _updateReleaseNotes, value))
            {
                OnPropertyChanged(nameof(HasUpdateReleaseNotes));
            }
        }
    }

    public bool HasUpdateReleaseNotes => !string.IsNullOrWhiteSpace(_updateReleaseNotes);

    public string UpdateInstallButtonText =>
        _hasUpdateAvailable && _latestUpdate is not null && !string.IsNullOrWhiteSpace(_latestUpdate.LatestVersion)
            ? $"Update to v{_latestUpdate.LatestVersion}"
            : "Install Update";

    public bool CanCheckForUpdates => !IsCheckingForUpdates && !IsInstallingUpdate;

    public bool CanInstallUpdate =>
        HasUpdateAvailable &&
        !IsCheckingForUpdates &&
        !IsInstallingUpdate &&
        !string.IsNullOrWhiteSpace(_latestUpdate?.DownloadUrl);

    public async Task<UpdateCheckResult?> CheckForUpdatesAsync(bool silent = false, CancellationToken ct = default)
    {
        if (IsCheckingForUpdates || IsInstallingUpdate)
        {
            return null;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            IsCheckingForUpdates = true;
            if (!silent)
            {
                UpdateStatusText = "Checking GitHub Releases for updates...";
                UpdateProgressText = string.Empty;
            }
        });

        try
        {
            var result = await _updater.CheckForUpdateAsync(AppContext.BaseDirectory, ct).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
            {
                _latestUpdate = result;
                UpdateStatusText = result.Message;
                UpdateReleaseNotes = result.ReleaseNotes;
                HasUpdateAvailable = result.Success && result.HasUpdate;
                OnPropertyChanged(nameof(UpdateInstallButtonText));
                OnPropertyChanged(nameof(CanInstallUpdate));

                if (result.Success && result.HasUpdate)
                {
                    string kindLabel = result.PackageKind == UpdatePackageKind.InstallerExe ? "Setup installer" : "Portable package";
                    UpdateBannerTitle = $"Flowpull v{result.LatestVersion} is available";
                    UpdateBannerSubtitle = !string.IsNullOrWhiteSpace(result.AssetName)
                        ? $"{kindLabel}: {result.AssetName} ({FormatHelper.FormatBytes(result.AssetSizeBytes)})"
                        : result.Message;
                    ShowUpdateBanner = true;
                }
                else if (!silent)
                {
                    ShowUpdateBanner = false;
                }
            });
            return result;
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => IsCheckingForUpdates = false);
        }
    }

    public async Task<bool> InstallAvailableUpdateAsync(CancellationToken ct = default)
    {
        if (_latestUpdate is null || !CanInstallUpdate)
        {
            return false;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            IsInstallingUpdate = true;
            UpdateProgressText = "Preparing update...";
        });

        try
        {
            var progress = new Progress<string>(msg =>
            {
                _dispatcher.BeginInvoke(() => UpdateProgressText = msg);
            });

            var prepared = await _updater.DownloadAndStageUpdateAsync(
                _latestUpdate,
                AppContext.BaseDirectory,
                Environment.ProcessId,
                progress,
                ct).ConfigureAwait(false);

            if (!prepared.Success)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    UpdateStatusText = prepared.Message;
                    UpdateProgressText = prepared.Message;
                });
                return false;
            }

            if (!_updater.TryLaunchApplyScript(prepared, out string? launchError))
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    string msg = $"Failed to launch updater: {launchError}";
                    UpdateStatusText = msg;
                    UpdateProgressText = msg;
                });
                return false;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                UpdateStatusText = prepared.Message;
                UpdateProgressText = prepared.Message;
                ShowUpdateBanner = false;
            });

            RequestRestartForUpdateCallback?.Invoke();
            return true;
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => IsInstallingUpdate = false);
        }
    }

    public void DismissUpdateBanner() => ShowUpdateBanner = false;

    public void OpenUpdateReleasePage()
    {
        string url = GitHubReleaseUpdater.ResolveSafeReleasesPageUrl(_latestUpdate?.HtmlUrl);
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    public AppSettings Settings
    {
        get => _settings;
        private set
        {
            if (SetProperty(ref _settings, value))
            {
                UpdateFreeDiskSpace();
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                DownloadsView.Refresh();
            }
        }
    }

    public SidebarFilterItem? SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (ReferenceEquals(_selectedFilter, value))
            {
                return;
            }

            if (_selectedFilter is not null)
            {
                _selectedFilter.IsSelected = false;
            }

            _selectedFilter = value;
            if (_selectedFilter is not null)
            {
                _selectedFilter.IsSelected = true;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(HeaderTitle));
            DownloadsView.Refresh();
        }
    }

    public string HeaderTitle => SelectedFilter?.Title ?? "All downloads";

    public string HeaderSubtitle
    {
        get
        {
            long totalSize = Downloads.Sum(d => d.TotalBytes ?? d.DownloadedBytes);
            return $"{Downloads.Count} items · {ActiveCount} active · {FormatHelper.FormatBytes(totalSize)} total";
        }
    }

    public DownloadItemViewModel? SelectedDownload
    {
        get => _selectedDownload;
        set
        {
            if (SetProperty(ref _selectedDownload, value))
            {
                OnPropertyChanged(nameof(HasSelectedDownload));
                OnPropertyChanged(nameof(ShowDetailsPane));
            }
        }
    }

    public bool HasSelectedDownload => SelectedDownload is not null;

    public bool IsDetailsPaneVisible
    {
        get => _isDetailsPaneVisible;
        set
        {
            if (SetProperty(ref _isDetailsPaneVisible, value))
            {
                OnPropertyChanged(nameof(ShowDetailsPane));
            }
        }
    }

    public bool ShowDetailsPane => IsDetailsPaneVisible && SelectedDownload is not null;

    public bool IsCompactRows
    {
        get => _isCompactRows;
        set
        {
            if (SetProperty(ref _isCompactRows, value))
            {
                OnPropertyChanged(nameof(RowHeight));
            }
        }
    }

    public double RowHeight => IsCompactRows ? 36 : 58;

    public bool IsSidebarCollapsed
    {
        get => _isSidebarCollapsed;
        set
        {
            if (SetProperty(ref _isSidebarCollapsed, value))
            {
                OnPropertyChanged(nameof(SidebarWidth));
            }
        }
    }

    public double SidebarWidth => IsSidebarCollapsed ? 0 : 216;

    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        set
        {
            if (SetProperty(ref _isDarkTheme, value))
            {
                ThemeManager.ApplyTheme(value);
                OnPropertyChanged(nameof(ThemeIconKey));
            }
        }
    }

    public string ThemeIconKey => IsDarkTheme ? "IconSun" : "IconMoon";

    public double AggregateSpeedBps
    {
        get => _aggregateSpeedBps;
        private set
        {
            if (SetProperty(ref _aggregateSpeedBps, value))
            {
                OnPropertyChanged(nameof(AggregateSpeedText));
                OnPropertyChanged(nameof(AggregateSpeedNumber));
                OnPropertyChanged(nameof(AggregateSpeedUnit));
            }
        }
    }

    public string AggregateSpeedText => AggregateSpeedBps <= 0.5 ? "0 B/s" : FormatHelper.FormatSpeed(AggregateSpeedBps);

    public string AggregateSpeedNumber
    {
        get
        {
            string formatted = AggregateSpeedText;
            int sp = formatted.IndexOf(' ');
            return sp > 0 ? formatted[..sp] : formatted;
        }
    }

    public string AggregateSpeedUnit
    {
        get
        {
            string formatted = AggregateSpeedText;
            int sp = formatted.IndexOf(' ');
            return sp > 0 ? formatted[(sp + 1)..] : string.Empty;
        }
    }

    public string PeakSpeedText => _peakSpeedBps <= 0.5 ? "0 B/s" : FormatHelper.FormatSpeed(_peakSpeedBps);

    public int TotalCount => Downloads.Count;
    public int ActiveCount => Downloads.Count(d => d.IsActive);
    public int WaitingCount => Downloads.Count(d => d.IsWaiting);
    public int QueuedCount => Downloads.Count(d => d.Status == DownloadStatus.Queued);
    public int CompletedCount => Downloads.Count(d => d.Status == DownloadStatus.Completed);
    public int FailedCount => Downloads.Count(d => d.Status == DownloadStatus.Failed);
    public bool HasDownloads => Downloads.Count > 0;

    public string RemainingBytesText
    {
        get
        {
            long rem = Downloads
                .Where(d => d.Status != DownloadStatus.Completed && d.TotalBytes.HasValue)
                .Sum(d => Math.Max(0, d.TotalBytes!.Value - d.DownloadedBytes));
            return rem > 0 ? $"{FormatHelper.FormatBytes(rem)} to go" : "Up to date";
        }
    }

    public string FreeDiskSpaceText
    {
        get => _freeDiskSpaceText;
        private set => SetProperty(ref _freeDiskSpaceText, value);
    }

    public string ActiveQueueSummary
    {
        get => _activeQueueSummary;
        private set => SetProperty(ref _activeQueueSummary, value);
    }

    public bool ClipboardMonitorEnabled
    {
        get => _clipboardMonitorEnabled;
        set
        {
            if (SetProperty(ref _clipboardMonitorEnabled, value))
            {
                ClipboardSettingChanged?.Invoke(value);
                _ = PersistClipboardEnabledAsync(value);
            }
        }
    }

    public SpeedPresetOption SelectedSpeedPreset
    {
        get => _selectedSpeedPreset;
        set
        {
            if (value is not null && SetProperty(ref _selectedSpeedPreset, value))
            {
                _ = _manager.UpdateGlobalRateLimitAsync(value.BytesPerSecond);
                OnPropertyChanged(nameof(GlobalLimitLabel));
            }
        }
    }

    public string GlobalLimitLabel => _selectedSpeedPreset.Label;

    public Uri? PendingClipboardUrl
    {
        get => _pendingClipboardUrl;
        private set
        {
            if (SetProperty(ref _pendingClipboardUrl, value))
            {
                OnPropertyChanged(nameof(PendingClipboardUrlText));
            }
        }
    }

    public string PendingClipboardUrlText => PendingClipboardUrl?.AbsoluteUri ?? string.Empty;

    public bool HasPendingClipboardUrl
    {
        get => _hasPendingClipboardUrl;
        private set => SetProperty(ref _hasPendingClipboardUrl, value);
    }

    public async Task LoadAsync()
    {
        Settings = await _manager.Store.GetSettingsAsync().ConfigureAwait(true);
        _clipboardMonitorEnabled = Settings.ClipboardMonitorEnabled;
        OnPropertyChanged(nameof(ClipboardMonitorEnabled));
        ClipboardSettingChanged?.Invoke(_clipboardMonitorEnabled);

        var matchingPreset = SpeedPresets.FirstOrDefault(p => p.BytesPerSecond == Settings.GlobalRateLimitBytesPerSecond);
        if (matchingPreset is not null)
        {
            _selectedSpeedPreset = matchingPreset;
            OnPropertyChanged(nameof(SelectedSpeedPreset));
            OnPropertyChanged(nameof(GlobalLimitLabel));
        }

        await ReloadSidebarAsync().ConfigureAwait(true);

        var jobs = await _manager.GetAllJobsAsync().ConfigureAwait(true);
        Downloads.Clear();
        _itemMap.Clear();
        foreach (var job in jobs)
        {
            var vm = new DownloadItemViewModel(
                job,
                _categoryNames.GetValueOrDefault(job.CategoryId, "General"),
                _queueNames.GetValueOrDefault(job.QueueId, "Main Queue"));
            var segs = await _manager.GetSegmentsAsync(job.Id).ConfigureAwait(true);
            if (segs.Count > 0)
            {
                vm.ApplySegments(segs);
            }

            _itemMap[job.Id] = vm;
            Downloads.Add(vm);
        }

        RefreshCounts();
        DownloadsView.Refresh();
        UpdateFreeDiskSpace();
    }

    public async Task ReloadSidebarAsync()
    {
        var prevKind = SelectedFilter?.Kind ?? SidebarFilterKind.All;
        var prevTarget = SelectedFilter?.TargetId;

        PrimaryFilters.Clear();
        PrimaryFilters.Add(new SidebarFilterItem { Title = "All Downloads", Kind = SidebarFilterKind.All, IconKey = "IconAll" });
        PrimaryFilters.Add(new SidebarFilterItem { Title = "Active", Kind = SidebarFilterKind.Active, IconKey = "IconDownloadCircle" });
        PrimaryFilters.Add(new SidebarFilterItem { Title = "Queued", Kind = SidebarFilterKind.Queued, IconKey = "IconClockCircle" });
        PrimaryFilters.Add(new SidebarFilterItem { Title = "Completed", Kind = SidebarFilterKind.Completed, IconKey = "IconCheckCircle" });
        PrimaryFilters.Add(new SidebarFilterItem { Title = "Paused", Kind = SidebarFilterKind.Paused, IconKey = "IconPauseCircle" });
        PrimaryFilters.Add(new SidebarFilterItem { Title = "Errors", Kind = SidebarFilterKind.Failed, IconKey = "IconAlertCircle" });

        var categories = await _manager.Store.GetAllCategoriesAsync().ConfigureAwait(true);
        CategoryFilters.Clear();
        _categoryNames.Clear();
        foreach (var cat in categories)
        {
            _categoryNames[cat.Id] = cat.Name;
            string iconKey = cat.Name.ToLowerInvariant() switch
            {
                "videos" => "IconVideo",
                "music" => "IconMusic",
                "documents" => "IconDocument",
                "programs" => "IconProgram",
                "compressed" => "IconArchive",
                "images" => "IconImage",
                _ => "IconFile"
            };
            CategoryFilters.Add(new SidebarFilterItem { Title = cat.Name, Kind = SidebarFilterKind.Category, IconKey = iconKey, TargetId = cat.Id });
        }

        var queues = await _manager.Store.GetAllQueuesAsync().ConfigureAwait(true);
        QueueFilters.Clear();
        _queueNames.Clear();
        foreach (var q in queues)
        {
            _queueNames[q.Id] = q.Name;
            string? schedBadge = q.ScheduleEnabled && q.ScheduleStartTime.HasValue
                ? q.ScheduleStartTime.Value.ToString("HH:mm")
                : null;
            QueueFilters.Add(new SidebarFilterItem
            {
                Title = q.Name,
                Kind = SidebarFilterKind.Queue,
                IconKey = q.ScheduleEnabled ? "IconClock" : "IconQueue",
                TargetId = q.Id,
                BadgeText = schedBadge
            });
        }

        SidebarFilterItem? restored =
            PrimaryFilters.Concat(CategoryFilters).Concat(QueueFilters)
                .FirstOrDefault(f => f.Kind == prevKind && f.TargetId == prevTarget)
            ?? PrimaryFilters.FirstOrDefault();

        SelectedFilter = restored;
        RefreshCounts();
    }

    public async Task ReloadSettingsAsync()
    {
        Settings = await _manager.Store.GetSettingsAsync().ConfigureAwait(true);
        _clipboardMonitorEnabled = Settings.ClipboardMonitorEnabled;
        OnPropertyChanged(nameof(ClipboardMonitorEnabled));
        ClipboardSettingChanged?.Invoke(_clipboardMonitorEnabled);
        var matching = SpeedPresets.FirstOrDefault(p => p.BytesPerSecond == Settings.GlobalRateLimitBytesPerSecond);
        if (matching is not null)
        {
            _selectedSpeedPreset = matching;
            OnPropertyChanged(nameof(SelectedSpeedPreset));
            OnPropertyChanged(nameof(GlobalLimitLabel));
        }

        UpdateFreeDiskSpace();
    }

    public void CycleSpeedLimitPreset()
    {
        int idx = 0;
        for (int i = 0; i < SpeedPresets.Count; i++)
        {
            if (SpeedPresets[i].BytesPerSecond == SelectedSpeedPreset.BytesPerSecond)
            {
                idx = (i + 1) % SpeedPresets.Count;
                break;
            }
        }

        SelectedSpeedPreset = SpeedPresets[idx];
    }

    public void NotifyClipboardUrlDetected(IReadOnlyList<Uri> urls)
    {
        if (urls.Count == 0)
        {
            return;
        }

        PendingClipboardUrl = urls[0];
        HasPendingClipboardUrl = true;
    }

    public void DismissClipboardBanner()
    {
        HasPendingClipboardUrl = false;
        PendingClipboardUrl = null;
    }

    public async Task AcceptClipboardBannerDirectAsync()
    {
        var url = PendingClipboardUrl;
        DismissClipboardBanner();
        if (url is not null)
        {
            var job = await _manager.AddDownloadAsync(new AddDownloadOptions { Url = url, StartImmediately = true }).ConfigureAwait(true);
            if (Settings.ShowProgressDialogOnStart && _itemMap.TryGetValue(job.Id, out var vm))
            {
                OpenProgressWindowRequested?.Invoke(vm);
            }
        }
    }

    public async Task ClearCompletedAsync()
    {
        var completed = Downloads.Where(d => d.IsCompleted).ToList();
        await RemoveSelectedAsync(completed, deleteFiles: false).ConfigureAwait(true);
    }

    public async Task ResumeSelectedAsync(IEnumerable<DownloadItemViewModel> items)
    {
        foreach (var item in items.ToList())
        {
            await _manager.StartOrResumeAsync(item.Id).ConfigureAwait(true);
        }
    }

    public async Task PauseSelectedAsync(IEnumerable<DownloadItemViewModel> items)
    {
        foreach (var item in items.ToList())
        {
            await _manager.PauseAsync(item.Id).ConfigureAwait(true);
        }
    }

    public async Task RemoveSelectedAsync(IEnumerable<DownloadItemViewModel> items, bool deleteFiles)
    {
        foreach (var item in items.ToList())
        {
            await _manager.CancelAndRemoveAsync(item.Id, deleteFiles).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Populates realistic in-memory showcase rows exclusively for <c>--demo-screenshot</c> visual QA.
    /// Never touches SQLite or initiates any network call.
    /// </summary>
    public void LoadDemoPreviewItems()
    {
        var mainQ = QueueFilters.FirstOrDefault()?.TargetId ?? Guid.NewGuid();
        var catCompressed = CategoryFilters.FirstOrDefault(c => c.Title == "Compressed")?.TargetId ?? Guid.NewGuid();
        var catPrograms = CategoryFilters.FirstOrDefault(c => c.Title == "Programs")?.TargetId ?? Guid.NewGuid();
        var catVideos = CategoryFilters.FirstOrDefault(c => c.Title == "Videos")?.TargetId ?? Guid.NewGuid();
        var catDocs = CategoryFilters.FirstOrDefault(c => c.Title == "Documents")?.TargetId ?? Guid.NewGuid();
        var catMusic = CategoryFilters.FirstOrDefault(c => c.Title == "Music")?.TargetId ?? Guid.NewGuid();
        var now = DateTimeOffset.Now;

        DownloadJob Make(string name, string url, Guid catId, DownloadStatus st, long? total, long dl, ProxyConfig proxy, TimeSpan age, string? err = null) =>
            new(Guid.NewGuid(), new Uri(url), null, @"C:\Downloads\" + name, @"C:\Downloads\" + name + ".flowpart", name,
                catId, mainQ, st, total, dl, true, "\"v1\"", null, "application/octet-stream",
                new Dictionary<string, string>(), proxy, false, 8, 0, null, err, now - age, now, st == DownloadStatus.Completed ? now : null, 1);

        Downloads.Clear();
        _itemMap.Clear();

        var ubuntu = new DownloadItemViewModel(
            Make("ubuntu-26.04-desktop-amd64.iso", "https://releases.ubuntu.com/26.04/ubuntu-26.04-desktop-amd64.iso", catCompressed, DownloadStatus.Downloading, 6_200_000_000L, 4_020_000_000L, ProxyConfig.Direct, TimeSpan.FromMinutes(18)),
            "Compressed", "Main Queue");
        ubuntu.SeedPreviewMetrics(22_800_000, [14e6, 17e6, 19e6, 21e6, 23e6, 22e6, 24e6, 22.8e6], TimeSpan.FromSeconds(96), 8);

        var blender = new DownloadItemViewModel(
            Make("Blender-5.1-windows-x64.msi", "https://download.blender.org/release/Blender5.1/Blender-5.1-windows-x64.msi", catPrograms, DownloadStatus.Downloading, 412_000_000L, 286_000_000L, ProxyConfig.Socks5("127.0.0.1", 1080), TimeSpan.FromHours(14)),
            "Programs", "Main Queue");
        long chunk = 412_000_000L / 8;
        var segs = new List<SegmentCheckpoint>();
        double[] fracs = [0.95, 0.72, 0.88, 0.56, 0.81, 0.64, 0.90, 0.74];
        for (int i = 0; i < 8; i++)
        {
            long s = i * chunk;
            long e = i == 7 ? 411_999_999L : s + chunk - 1;
            long pos = s + (long)((e - s + 1) * fracs[i]);
            segs.Add(new SegmentCheckpoint(i, s, pos, e, SegmentState.Active));
        }

        blender.ApplySegments(segs);
        var blenderHist = new double[GraphSampleCount];
        for (int i = 0; i < blenderHist.Length; i++)
        {
            double w = Math.Sin(i * 0.35) * 1.4e6 + Math.Cos(i * 0.17) * 0.9e6;
            blenderHist[i] = Math.Clamp(9.2e6 + w + (i * 35_000), 6.2e6, 12.6e6);
        }

        blenderHist[^1] = 10_900_000;
        blender.SeedPreviewMetrics(10_900_000, blenderHist, TimeSpan.FromSeconds(11), 8);

        var backup = new DownloadItemViewModel(
            Make("nextcloud-backup-2027.tar.zst", "https://cloud.example.com/remote.php/dav/files/alice/backup.tar.zst", catCompressed, DownloadStatus.Downloading, 3_400_000_000L, 980_000_000L, ProxyConfig.Http("127.0.0.1", 8080), TimeSpan.FromHours(3)),
            "Compressed", "Main Queue");
        backup.SeedPreviewMetrics(9_600_000, [6e6, 7.5e6, 8.4e6, 9.1e6, 9.6e6], TimeSpan.FromSeconds(252), 6);

        var docs = new DownloadItemViewModel(
            Make("dotnet-10-architecture.pdf", "https://cdn.example.com/docs/dotnet-10-architecture.pdf", catDocs, DownloadStatus.Completed, 31_200_000L, 31_200_000L, ProxyConfig.Direct, TimeSpan.FromHours(6)),
            "Documents", "Main Queue");

        var dataset = new DownloadItemViewModel(
            Make("imagenet-subset-part01.tar.gz", "https://data.example.org/imagenet-subset-part01.tar.gz", catCompressed, DownloadStatus.Paused, 1_840_000_000L, 810_000_000L, ProxyConfig.Direct, TimeSpan.FromDays(1)),
            "Compressed", "Main Queue");

        var video = new DownloadItemViewModel(
            Make("conference-keynote-4k.mp4", "https://media.example.org/conference-keynote-4k.mp4", catVideos, DownloadStatus.Queued, 2_100_000_000L, 0, ProxyConfig.Direct, TimeSpan.FromDays(1).Add(TimeSpan.FromHours(2))),
            "Videos", "Secondary Queue");

        var album = new DownloadItemViewModel(
            Make("soundtrack-lossless-flac.zip", "https://audio.example.org/soundtrack-lossless-flac.zip", catMusic, DownloadStatus.Completed, 612_000_000L, 612_000_000L, ProxyConfig.Direct, TimeSpan.FromDays(2)),
            "Music", "Main Queue");

        var errItem = new DownloadItemViewModel(
            Make("restricted-build-symbols.zip", "https://ci.example.edu/restricted-build-symbols.zip", catCompressed, DownloadStatus.Failed, 1_300_000_000L, 350_000_000L, ProxyConfig.Direct, TimeSpan.FromDays(2), "Server returned 403 Forbidden"),
            "Compressed", "Main Queue");

        foreach (var vm in new[] { ubuntu, blender, backup, docs, dataset, video, album, errItem })
        {
            _itemMap[vm.Id] = vm;
            Downloads.Add(vm);
        }

        for (int i = 0; i < _speedRing.Length; i++)
        {
            double wave = Math.Sin(i * 0.28) * 3.5e6 + Math.Cos(i * 0.13) * 2.2e6;
            _speedRing[i] = Math.Clamp(38e6 + wave + (i * 110_000), 26e6, 46e6);
        }

        _speedRing[^1] = 43_800_000;
        AggregateSpeedBps = 43_800_000;
        _peakSpeedBps = _speedRing.Max();
        OnPropertyChanged(nameof(PeakSpeedText));
        SpeedGraphUpdated?.Invoke(_speedRing, _peakSpeedBps);

        SelectedDownload = blender;
        IsDetailsPaneVisible = true;
        FreeDiskSpaceText = "412.4 GB free";
        ActiveQueueSummary = "Main Queue running";
        RefreshCounts();
        DownloadsView.Refresh();
    }

    public static void OpenFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch
        {
        }
    }

    public static void OpenFolder(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
                }
            }
        }
        catch
        {
        }
    }

    private bool FilterDownload(object obj)
    {
        if (obj is not DownloadItemViewModel item)
        {
            return false;
        }

        if (_selectedFilter is not null)
        {
            bool sidebarMatch = _selectedFilter.Kind switch
            {
                SidebarFilterKind.All => true,
                SidebarFilterKind.Active => item.IsActive,
                SidebarFilterKind.Queued => item.Status == DownloadStatus.Queued,
                SidebarFilterKind.Completed => item.IsCompleted,
                SidebarFilterKind.Paused => item.Status is DownloadStatus.Paused or DownloadStatus.Canceled,
                SidebarFilterKind.Failed => item.Status == DownloadStatus.Failed,
                SidebarFilterKind.Category => item.CategoryId == _selectedFilter.TargetId,
                SidebarFilterKind.Queue => item.QueueId == _selectedFilter.TargetId,
                _ => true
            };

            if (!sidebarMatch)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            string q = _searchText.Trim();
            if (!item.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.Url.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.HostName.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void RefreshCounts()
    {
        foreach (var f in PrimaryFilters)
        {
            f.Count = f.Kind switch
            {
                SidebarFilterKind.All => Downloads.Count,
                SidebarFilterKind.Active => Downloads.Count(d => d.IsActive),
                SidebarFilterKind.Queued => Downloads.Count(d => d.Status == DownloadStatus.Queued),
                SidebarFilterKind.Completed => Downloads.Count(d => d.IsCompleted),
                SidebarFilterKind.Paused => Downloads.Count(d => d.Status is DownloadStatus.Paused or DownloadStatus.Canceled),
                SidebarFilterKind.Failed => Downloads.Count(d => d.Status == DownloadStatus.Failed),
                _ => 0
            };
        }

        foreach (var c in CategoryFilters)
        {
            c.Count = Downloads.Count(d => d.CategoryId == c.TargetId);
        }

        foreach (var q in QueueFilters)
        {
            q.Count = Downloads.Count(d => d.QueueId == q.TargetId);
        }

        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(ActiveCount));
        OnPropertyChanged(nameof(WaitingCount));
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(CompletedCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(HasDownloads));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(RemainingBytesText));

        var activeQueue = Downloads.FirstOrDefault(d => d.IsActive)?.QueueName;
        ActiveQueueSummary = activeQueue is not null ? $"{activeQueue} running" : "All queues idle";
    }

    private void UpdateFreeDiskSpace()
    {
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(Settings.DefaultDownloadDirectory)) ?? "C:\\";
            var drive = new DriveInfo(root);
            if (drive.IsReady)
            {
                FreeDiskSpaceText = $"{FormatHelper.FormatBytes(drive.AvailableFreeSpace)} free";
            }
        }
        catch
        {
            FreeDiskSpaceText = string.Empty;
        }
    }

    private void OnGraphTick()
    {
        Array.Copy(_speedRing, 1, _speedRing, 0, _speedRing.Length - 1);
        _speedRing[^1] = AggregateSpeedBps;
        if (AggregateSpeedBps > _peakSpeedBps)
        {
            _peakSpeedBps = AggregateSpeedBps;
            OnPropertyChanged(nameof(PeakSpeedText));
        }

        SpeedGraphUpdated?.Invoke(_speedRing, _peakSpeedBps);
        TooltipUpdated?.Invoke(ActiveCount > 0 ? $"Flowpull — {ActiveCount} active ({AggregateSpeedText})" : "Flowpull — Idle");
    }

    private async Task PersistClipboardEnabledAsync(bool enabled)
    {
        try
        {
            var current = await _manager.Store.GetSettingsAsync().ConfigureAwait(false);
            await _manager.Store.SaveSettingsAsync(current with { ClipboardMonitorEnabled = enabled }).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void OnManagerJobAdded(object? sender, DownloadJob job)
    {
        _dispatcher.BeginInvoke(() =>
        {
            string cat = _categoryNames.GetValueOrDefault(job.CategoryId, "General");
            string q = _queueNames.GetValueOrDefault(job.QueueId, "Main Queue");
            if (!_itemMap.TryGetValue(job.Id, out var vm))
            {
                vm = new DownloadItemViewModel(job, cat, q);
                _itemMap[job.Id] = vm;
                Downloads.Add(vm);
            }
            else
            {
                vm.ApplyJob(job, cat, q);
            }

            RefreshCounts();
            DownloadsView.Refresh();
        });
    }

    private void OnManagerJobUpdated(object? sender, DownloadJob job)
    {
        _dispatcher.BeginInvoke(() =>
        {
            string cat = _categoryNames.GetValueOrDefault(job.CategoryId, "General");
            string q = _queueNames.GetValueOrDefault(job.QueueId, "Main Queue");
            if (_itemMap.TryGetValue(job.Id, out var vm))
            {
                vm.ApplyJob(job, cat, q);
            }
            else
            {
                vm = new DownloadItemViewModel(job, cat, q);
                _itemMap[job.Id] = vm;
                Downloads.Add(vm);
            }

            RefreshCounts();
            DownloadsView.Refresh();
        });
    }

    private void OnManagerJobRemoved(object? sender, Guid id)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_itemMap.Remove(id, out var vm))
            {
                if (ReferenceEquals(SelectedDownload, vm))
                {
                    SelectedDownload = null;
                }

                Downloads.Remove(vm);
            }

            RefreshCounts();
            DownloadsView.Refresh();
        });
    }

    private void OnManagerProgressUpdated(object? sender, DownloadProgressSnapshot snap)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_itemMap.TryGetValue(snap.DownloadId, out var vm))
            {
                vm.ApplyProgress(snap);
                OnPropertyChanged(nameof(RemainingBytesText));
            }
        }, DispatcherPriority.Background);
    }

    private void OnManagerAggregateSpeedUpdated(object? sender, double speedBps)
    {
        _dispatcher.BeginInvoke(() =>
        {
            AggregateSpeedBps = speedBps;
        }, DispatcherPriority.Background);
    }

    public void Dispose()
    {
        _graphTimer.Stop();
        _manager.JobAdded -= OnManagerJobAdded;
        _manager.JobUpdated -= OnManagerJobUpdated;
        _manager.JobRemoved -= OnManagerJobRemoved;
        _manager.ProgressUpdated -= OnManagerProgressUpdated;
        _manager.AggregateSpeedUpdated -= OnManagerAggregateSpeedUpdated;
        if (_ownsUpdater && _updater is IDisposable disposableUpdater)
        {
            disposableUpdater.Dispose();
        }
    }
}
