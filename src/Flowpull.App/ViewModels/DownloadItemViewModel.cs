using System.Collections.ObjectModel;
using System.Windows.Media;
using Flowpull.App.Services;
using Flowpull.Core.Models;
using Flowpull.Engine.Models;

namespace Flowpull.App.ViewModels;

public sealed class DownloadItemViewModel : ObservableObject
{
    private const int SpeedHistoryLen = 60;

    private static readonly Brush VideoTint = CreateFrozenBrush(0x8B, 0x7B, 0xFF);
    private static readonly Brush VideoSoft = CreateFrozenBrush(0x8B, 0x7B, 0xFF, 0x22);
    private static readonly Brush MusicTint = CreateFrozenBrush(0xFF, 0x7F, 0x8F);
    private static readonly Brush MusicSoft = CreateFrozenBrush(0xFF, 0x7F, 0x8F, 0x22);
    private static readonly Brush ImageTint = CreateFrozenBrush(0x2E, 0xD3, 0xA9);
    private static readonly Brush ImageSoft = CreateFrozenBrush(0x2E, 0xD3, 0xA9, 0x22);
    private static readonly Brush ArchiveTint = CreateFrozenBrush(0xF2, 0xC1, 0x4E);
    private static readonly Brush ArchiveSoft = CreateFrozenBrush(0xF2, 0xC1, 0x4E, 0x22);
    private static readonly Brush DocTint = CreateFrozenBrush(0x46, 0xA8, 0xFF);
    private static readonly Brush DocSoft = CreateFrozenBrush(0x46, 0xA8, 0xFF, 0x22);
    private static readonly Brush ProgramTint = CreateFrozenBrush(0xA3, 0xA7, 0xB5);
    private static readonly Brush ProgramSoft = CreateFrozenBrush(0xA3, 0xA7, 0xB5, 0x22);
    private static readonly Brush OtherTint = CreateFrozenBrush(0x80, 0x85, 0x9A);
    private static readonly Brush OtherSoft = CreateFrozenBrush(0x80, 0x85, 0x9A, 0x22);

    private readonly double[] _speedHistory = new double[SpeedHistoryLen];
    private double _speedSum;
    private int _speedSamplesCount;

    private string _fileName = string.Empty;
    private string _url = string.Empty;
    private string _hostName = string.Empty;
    private string _destinationPath = string.Empty;
    private Guid _categoryId;
    private string _categoryName = "General";
    private Guid _queueId;
    private string _queueName = "Main Queue";
    private DownloadStatus _status;
    private long? _totalBytes;
    private long _downloadedBytes;
    private bool _supportsRange;
    private double _speedBytesPerSecond;
    private double _peakSpeedBps;
    private TimeSpan? _eta;
    private int _activeWorkers;
    private int _maxConnections;
    private long _rateLimitBps;
    private ProxyConfig _proxy = ProxyConfig.Direct;
    private string? _errorCode;
    private string? _errorMessage;
    private string? _warningMessage;
    private string? _lastWarning;
    private string? _expectedChecksum;
    private string? _computedChecksum;
    private ChecksumStatus _checksumStatus;
    private IReadOnlyList<SegmentCheckpoint> _segments = [];
    private DateTimeOffset _createdUtc;

    public DownloadItemViewModel(DownloadJob job, string categoryName = "General", string queueName = "Main Queue")
    {
        Id = job.Id;
        _categoryName = categoryName;
        _queueName = queueName;
        ApplyJob(job, categoryName, queueName);
    }

    public Guid Id { get; }
    public ObservableCollection<SegmentRowViewModel> SegmentRows { get; } = [];

    public IReadOnlyList<double> SpeedHistory => _speedHistory;
    public double PeakSpeedBps => _peakSpeedBps;
    public string PeakSpeedText => _peakSpeedBps > 0.5 ? FormatHelper.FormatSpeed(_peakSpeedBps) : "—";
    public string AverageSpeedText => _speedSamplesCount > 0 ? FormatHelper.FormatSpeed(_speedSum / _speedSamplesCount) : "—";

    public string FileName
    {
        get => _fileName;
        private set => SetProperty(ref _fileName, value);
    }

    public string Url
    {
        get => _url;
        private set => SetProperty(ref _url, value);
    }

    public string HostName
    {
        get => _hostName;
        private set
        {
            if (SetProperty(ref _hostName, value))
            {
                OnPropertyChanged(nameof(SubtitleText));
            }
        }
    }

    public string DestinationPath
    {
        get => _destinationPath;
        private set => SetProperty(ref _destinationPath, value);
    }

    public Guid CategoryId
    {
        get => _categoryId;
        private set => SetProperty(ref _categoryId, value);
    }

    public string CategoryName
    {
        get => _categoryName;
        private set
        {
            if (SetProperty(ref _categoryName, value))
            {
                OnPropertyChanged(nameof(SubtitleText));
                OnPropertyChanged(nameof(CategoryIconKey));
                OnPropertyChanged(nameof(CategoryTintBrush));
                OnPropertyChanged(nameof(CategorySoftBrush));
            }
        }
    }

    public string CategoryIconKey => CategoryName.ToLowerInvariant() switch
    {
        "videos" or "video" => "IconVideo",
        "music" or "audio" => "IconMusic",
        "images" or "image" => "IconImage",
        "compressed" or "archives" => "IconArchive",
        "documents" => "IconDocument",
        "programs" => "IconProgram",
        _ => "IconFile"
    };

    public Brush CategoryTintBrush => CategoryName.ToLowerInvariant() switch
    {
        "videos" or "video" => VideoTint,
        "music" or "audio" => MusicTint,
        "images" or "image" => ImageTint,
        "compressed" or "archives" => ArchiveTint,
        "documents" => DocTint,
        "programs" => ProgramTint,
        _ => OtherTint
    };

    public Brush CategorySoftBrush => CategoryName.ToLowerInvariant() switch
    {
        "videos" or "video" => VideoSoft,
        "music" or "audio" => MusicSoft,
        "images" or "image" => ImageSoft,
        "compressed" or "archives" => ArchiveSoft,
        "documents" => DocSoft,
        "programs" => ProgramSoft,
        _ => OtherSoft
    };

    public Guid QueueId
    {
        get => _queueId;
        private set => SetProperty(ref _queueId, value);
    }

    public string QueueName
    {
        get => _queueName;
        private set => SetProperty(ref _queueName, value);
    }

    public DownloadStatus Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusIconKey));
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(IsCompleted));
                OnPropertyChanged(nameof(IsWaiting));
                OnPropertyChanged(nameof(CanPause));
                OnPropertyChanged(nameof(CanResume));
                OnPropertyChanged(nameof(CanRefreshLink));
                OnPropertyChanged(nameof(ProgressSummaryText));
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(ProgressText));
            }
        }
    }

    public string StatusText => Status switch
    {
        DownloadStatus.Queued => "Queued",
        DownloadStatus.Probing => "Connecting",
        DownloadStatus.Downloading => "Downloading",
        DownloadStatus.Paused => "Paused",
        DownloadStatus.Completed => "Completed",
        DownloadStatus.Failed => "Error",
        DownloadStatus.Canceled => "Stopped",
        _ => Status.ToString()
    };

    public string StatusIconKey => Status switch
    {
        DownloadStatus.Downloading or DownloadStatus.Probing => "IconDownloadCircle",
        DownloadStatus.Completed => "IconCheckCircle",
        DownloadStatus.Paused => "IconPauseCircle",
        DownloadStatus.Failed => "IconAlertCircle",
        _ => "IconClockCircle"
    };

    public bool IsActive => Status is DownloadStatus.Probing or DownloadStatus.Downloading;
    public bool IsCompleted => Status == DownloadStatus.Completed;
    public bool IsWaiting => Status is DownloadStatus.Queued or DownloadStatus.Paused or DownloadStatus.Canceled;
    public bool CanPause => Status is DownloadStatus.Queued or DownloadStatus.Probing or DownloadStatus.Downloading;
    public bool CanResume => Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Canceled;
    public bool CanRefreshLink => Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Canceled or DownloadStatus.Queued;

    public long? TotalBytes
    {
        get => _totalBytes;
        private set
        {
            if (SetProperty(ref _totalBytes, value))
            {
                OnPropertyChanged(nameof(SizeText));
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    public long DownloadedBytes
    {
        get => _downloadedBytes;
        private set
        {
            if (SetProperty(ref _downloadedBytes, value))
            {
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(DownloadedText));
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    public bool SupportsRange
    {
        get => _supportsRange;
        private set
        {
            if (SetProperty(ref _supportsRange, value))
            {
                OnPropertyChanged(nameof(SupportsRangeText));
            }
        }
    }

    public string SupportsRangeText => SupportsRange ? "Resumable" : "Single-stream";

    public string SizeText => FormatHelper.FormatBytes(TotalBytes);
    public string DownloadedText => FormatHelper.FormatBytes(DownloadedBytes);

    public string ProgressSummaryText =>
        Status == DownloadStatus.Completed
            ? FormatHelper.FormatBytes(TotalBytes ?? DownloadedBytes)
            : (TotalBytes.HasValue
                ? $"{FormatHelper.FormatBytes(DownloadedBytes)} / {FormatHelper.FormatBytes(TotalBytes)}"
                : FormatHelper.FormatBytes(DownloadedBytes));

    public double ProgressPercent
    {
        get
        {
            if (Status == DownloadStatus.Completed)
            {
                return 100.0;
            }

            if (!TotalBytes.HasValue || TotalBytes.Value <= 0)
            {
                return 0.0;
            }

            return Math.Clamp((double)DownloadedBytes * 100.0 / TotalBytes.Value, 0.0, 100.0);
        }
    }

    public string ProgressText =>
        Status == DownloadStatus.Completed
            ? "100%"
            : (TotalBytes.HasValue && TotalBytes.Value > 0 ? $"{ProgressPercent:F1}%" : FormatHelper.FormatBytes(DownloadedBytes));

    public double SpeedBytesPerSecond
    {
        get => _speedBytesPerSecond;
        private set
        {
            if (SetProperty(ref _speedBytesPerSecond, value))
            {
                OnPropertyChanged(nameof(SpeedText));
            }
        }
    }

    public string SpeedText => IsActive ? FormatHelper.FormatSpeed(SpeedBytesPerSecond) : "—";
    public string EtaText => IsActive ? FormatHelper.FormatEta(_eta) : "—";

    public int ActiveWorkers
    {
        get => _activeWorkers;
        private set
        {
            if (SetProperty(ref _activeWorkers, value))
            {
                OnPropertyChanged(nameof(ConnectionsText));
                OnPropertyChanged(nameof(ConnectionsBadgeText));
            }
        }
    }

    public int MaxConnections
    {
        get => _maxConnections;
        private set
        {
            if (SetProperty(ref _maxConnections, value))
            {
                OnPropertyChanged(nameof(ConnectionsText));
                OnPropertyChanged(nameof(ConnectionsBadgeText));
            }
        }
    }

    public string ConnectionsText => IsActive ? $"{ActiveWorkers} / {MaxConnections}" : $"0 / {MaxConnections}";
    public string ConnectionsBadgeText => IsActive ? $"{ActiveWorkers} conn" : $"{MaxConnections} max";

    public string RateLimitText => _rateLimitBps > 0 ? FormatHelper.FormatSpeed(_rateLimitBps) : "Unlimited";

    public string ProxyBadgeText => FormatHelper.FormatProxyBadge(_proxy);
    public string ProxyTooltip => FormatHelper.FormatProxyTooltip(_proxy);
    public bool HasExplicitProxy => _proxy.Mode is ProxyMode.Http or ProxyMode.Socks5;

    public string MetaLineText => $"{HostName} · {CategoryName}";

    public string SubtitleText =>
        HasExplicitProxy
            ? $"{HostName} · {CategoryName} · {ProxyBadgeText}"
            : $"{HostName} · {CategoryName}";

    public string SpeedOrDashText => IsActive ? FormatHelper.FormatSpeed(SpeedBytesPerSecond) : "—";
    public string EtaOrAddedText => IsActive ? $"{FormatHelper.FormatEta(_eta)} left" : AddedText;

    public string? ErrorCode
    {
        get => _errorCode;
        private set => SetProperty(ref _errorCode, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public string? WarningMessage
    {
        get => _warningMessage;
        private set
        {
            if (SetProperty(ref _warningMessage, value))
            {
                OnPropertyChanged(nameof(HasWarning));
            }
        }
    }

    public bool HasWarning => !string.IsNullOrWhiteSpace(_warningMessage);

    public string? ExpectedChecksum
    {
        get => _expectedChecksum;
        private set
        {
            if (SetProperty(ref _expectedChecksum, value))
            {
                OnPropertyChanged(nameof(HasExpectedChecksum));
                OnPropertyChanged(nameof(ChecksumBadgeText));
            }
        }
    }

    public bool HasExpectedChecksum => !string.IsNullOrWhiteSpace(_expectedChecksum);

    public string? ComputedChecksum
    {
        get => _computedChecksum;
        private set
        {
            if (SetProperty(ref _computedChecksum, value))
            {
                OnPropertyChanged(nameof(HasComputedChecksum));
            }
        }
    }

    public bool HasComputedChecksum => !string.IsNullOrWhiteSpace(_computedChecksum);

    public ChecksumStatus ChecksumStatus
    {
        get => _checksumStatus;
        private set
        {
            if (SetProperty(ref _checksumStatus, value))
            {
                OnPropertyChanged(nameof(ChecksumBadgeText));
                OnPropertyChanged(nameof(ChecksumStatusKind));
                OnPropertyChanged(nameof(HasChecksumStatus));
            }
        }
    }

    public bool HasChecksumStatus => _checksumStatus != ChecksumStatus.None;

    public string ChecksumStatusKind => _checksumStatus switch
    {
        ChecksumStatus.Verified => "Verified",
        ChecksumStatus.Mismatch or ChecksumStatus.Error or ChecksumStatus.FileMissing => "Mismatch",
        ChecksumStatus.Verifying => "Verifying",
        ChecksumStatus.Pending => "Pending",
        _ => "None"
    };

    public string ChecksumBadgeText => _checksumStatus switch
    {
        ChecksumStatus.Verified => "Verified",
        ChecksumStatus.Mismatch => "Mismatch",
        ChecksumStatus.Verifying => "Verifying...",
        ChecksumStatus.Pending => "Pending",
        ChecksumStatus.FileMissing => "Missing",
        ChecksumStatus.Error => "Error",
        _ => "None"
    };

    public string? LastWarning
    {
        get => _lastWarning;
        private set => SetProperty(ref _lastWarning, value);
    }

    public IReadOnlyList<SegmentCheckpoint> Segments
    {
        get => _segments;
        private set
        {
            if (SetProperty(ref _segments, value))
            {
                SyncSegmentRows(value);
                OnPropertyChanged(nameof(SegmentCountText));
            }
        }
    }

    public string SegmentCountText => Segments.Count > 0 ? $"{Segments.Count} segments" : "1 segment";

    public DateTimeOffset CreatedUtc
    {
        get => _createdUtc;
        private set
        {
            if (SetProperty(ref _createdUtc, value))
            {
                OnPropertyChanged(nameof(AddedText));
            }
        }
    }

    public string AddedText
    {
        get
        {
            var local = CreatedUtc.ToLocalTime();
            var today = DateTime.Now.Date;
            if (local.Date == today)
            {
                return $"Today {local:HH:mm}";
            }

            if (local.Date == today.AddDays(-1))
            {
                return $"Yesterday {local:HH:mm}";
            }

            return local.ToString("MMM dd, yyyy");
        }
    }

    public void ApplyJob(DownloadJob job, string? categoryName = null, string? queueName = null)
    {
        FileName = job.FileName;
        Url = job.Url.AbsoluteUri;
        HostName = job.Url.Host;
        DestinationPath = job.DestinationPath;
        CategoryId = job.CategoryId;
        if (categoryName is not null)
        {
            CategoryName = categoryName;
        }

        QueueId = job.QueueId;
        if (queueName is not null)
        {
            QueueName = queueName;
        }

        TotalBytes = job.TotalBytes;
        DownloadedBytes = job.DownloadedBytes;
        SupportsRange = job.SupportsRange;
        MaxConnections = job.MaxConnections;
        _rateLimitBps = job.PerDownloadRateLimitBytesPerSecond;
        OnPropertyChanged(nameof(RateLimitText));
        _proxy = job.Proxy;
        OnPropertyChanged(nameof(ProxyBadgeText));
        OnPropertyChanged(nameof(ProxyTooltip));
        OnPropertyChanged(nameof(SubtitleText));
        ErrorCode = job.ErrorCode;
        ErrorMessage = job.ErrorMessage;
        WarningMessage = job.WarningMessage;
        ExpectedChecksum = job.ExpectedChecksum;
        ComputedChecksum = job.ComputedChecksum;
        ChecksumStatus = job.ChecksumStatus;
        CreatedUtc = job.CreatedUtc;
        Status = job.Status;

        if (!IsActive)
        {
            SpeedBytesPerSecond = 0;
            _eta = null;
            OnPropertyChanged(nameof(EtaText));
            ActiveWorkers = 0;
        }
    }

    public void ApplyProgress(DownloadProgressSnapshot snap)
    {
        TotalBytes = snap.TotalBytes ?? TotalBytes;
        DownloadedBytes = snap.DownloadedBytes;
        SpeedBytesPerSecond = snap.BytesPerSecond;
        _eta = snap.EstimatedTimeRemaining;
        OnPropertyChanged(nameof(EtaText));
        ActiveWorkers = snap.ActiveWorkers;
        Segments = snap.Segments;
        LastWarning = snap.LastWarning;
        if (snap.State == DownloadEngineState.Completed && !string.IsNullOrWhiteSpace(snap.LastWarning))
        {
            WarningMessage = snap.LastWarning;
        }
        if (snap.Metadata is not null)
        {
            SupportsRange = snap.Metadata.SupportsRange;
        }

        RecordSpeedSample(snap.BytesPerSecond);

        if (snap.State == DownloadEngineState.Downloading)
        {
            Status = DownloadStatus.Downloading;
        }
        else if (snap.State == DownloadEngineState.Probing)
        {
            Status = DownloadStatus.Probing;
        }
        else if (snap.State == DownloadEngineState.Completed)
        {
            Status = DownloadStatus.Completed;
        }
    }

    public void ApplySegments(IReadOnlyList<SegmentCheckpoint> segments) => Segments = segments;

    public void SeedPreviewMetrics(double currentBps, double[] history, TimeSpan? eta, int activeWorkers)
    {
        SpeedBytesPerSecond = currentBps;
        _eta = eta;
        ActiveWorkers = activeWorkers;
        Array.Clear(_speedHistory);
        int copyLen = Math.Min(history.Length, _speedHistory.Length);
        Array.Copy(history, 0, _speedHistory, _speedHistory.Length - copyLen, copyLen);
        _peakSpeedBps = history.Length > 0 ? history.Max() : currentBps;
        _speedSum = history.Sum();
        _speedSamplesCount = history.Length;
        OnPropertyChanged(nameof(SpeedHistory));
        OnPropertyChanged(nameof(PeakSpeedText));
        OnPropertyChanged(nameof(AverageSpeedText));
        OnPropertyChanged(nameof(EtaText));
    }

    private void RecordSpeedSample(double bps)
    {
        Array.Copy(_speedHistory, 1, _speedHistory, 0, _speedHistory.Length - 1);
        _speedHistory[^1] = bps;
        if (bps > _peakSpeedBps)
        {
            _peakSpeedBps = bps;
            OnPropertyChanged(nameof(PeakSpeedText));
        }

        if (bps > 0)
        {
            _speedSum += bps;
            _speedSamplesCount++;
            OnPropertyChanged(nameof(AverageSpeedText));
        }

        OnPropertyChanged(nameof(SpeedHistory));
    }

    private void SyncSegmentRows(IReadOnlyList<SegmentCheckpoint> segments)
    {
        SegmentRows.Clear();
        for (int i = 0; i < segments.Count; i++)
        {
            SegmentRows.Add(new SegmentRowViewModel(i + 1, segments[i]));
        }
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
