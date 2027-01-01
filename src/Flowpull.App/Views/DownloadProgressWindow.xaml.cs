using System.ComponentModel;
using System.Windows;
using Flowpull.App.Services;
using Flowpull.App.ViewModels;
using Flowpull.Core;
using Flowpull.Core.Models;

namespace Flowpull.App.Views;

public partial class DownloadProgressWindow : Window
{
    private readonly DownloadManager _manager;
    private readonly DownloadItemViewModel _item;
    private bool _detailsExpanded = true;

    public DownloadProgressWindow(DownloadManager manager, DownloadItemViewModel item)
    {
        InitializeComponent();
        _manager = manager;
        _item = item;
        DataContext = item;
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this, ThemeManager.IsDarkTheme);

        _item.PropertyChanged += OnItemPropertyChanged;
        UpdateStateUi();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadItemViewModel.Status)
            or nameof(DownloadItemViewModel.LastWarning)
            or nameof(DownloadItemViewModel.WarningMessage)
            or nameof(DownloadItemViewModel.ChecksumStatus)
            or nameof(DownloadItemViewModel.ErrorMessage)
            or nameof(DownloadItemViewModel.ProgressText))
        {
            UpdateStateUi();
        }
    }

    private void UpdateStateUi()
    {
        Title = _item.IsCompleted
            ? $"Completed · {_item.FileName}"
            : $"{_item.StatusText} · {_item.ProgressText} · {_item.FileName}";

        if (_item.Status == DownloadStatus.Completed)
        {
            OpenFileButton.Visibility = Visibility.Visible;
            PauseResumeButton.Visibility = Visibility.Collapsed;
            CancelButton.Content = "Close";
            if (_item.ChecksumStatus == ChecksumStatus.Mismatch)
            {
                NoticeText.Text = "Checksum mismatch! The downloaded file does not match the expected hash.";
                NoticeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "DangerBrush");
            }
            else if (_item.HasWarning)
            {
                NoticeText.Text = _item.WarningMessage!;
                NoticeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "WarningBrush");
            }
            else if (_item.ChecksumStatus == ChecksumStatus.Verified)
            {
                NoticeText.Text = "Download completed and checksum verified.";
                NoticeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SuccessBrush");
            }
            else
            {
                NoticeText.Text = "Download completed successfully.";
                NoticeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SuccessBrush");
            }

            if (CloseOnCompleteCheck.IsChecked == true &&
                !_item.HasWarning &&
                _item.ChecksumStatus != ChecksumStatus.Mismatch)
            {
                Close();
            }
        }
        else if (_item.Status == DownloadStatus.Failed)
        {
            OpenFileButton.Visibility = Visibility.Collapsed;
            PauseResumeButton.Visibility = Visibility.Visible;
            PauseResumeButton.Content = "Retry";
            CancelButton.Content = "Cancel";
            NoticeText.Text = _item.ErrorMessage ?? "Download failed.";
            NoticeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "DangerBrush");
        }
        else
        {
            OpenFileButton.Visibility = Visibility.Collapsed;
            PauseResumeButton.Visibility = Visibility.Visible;
            PauseResumeButton.Content = _item.CanPause ? "Pause" : "Resume";
            CancelButton.Content = "Cancel";
            NoticeText.Text = _item.LastWarning ?? string.Empty;
            NoticeText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "WarningBrush");
        }

        UpdateChecksumPillStyle();
    }

    private void UpdateChecksumPillStyle()
    {
        if (ChecksumPill is null || ChecksumPillText is null)
        {
            return;
        }

        switch (_item.ChecksumStatus)
        {
            case ChecksumStatus.Verified:
                ChecksumPill.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "SuccessSoftBrush");
                ChecksumPill.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "SuccessBrush");
                ChecksumPillText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SuccessBrush");
                break;
            case ChecksumStatus.Mismatch:
            case ChecksumStatus.Error:
            case ChecksumStatus.FileMissing:
                ChecksumPill.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "DangerSoftBrush");
                ChecksumPill.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "DangerBrush");
                ChecksumPillText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "DangerBrush");
                break;
            case ChecksumStatus.Verifying:
                ChecksumPill.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "InfoSoftBrush");
                ChecksumPill.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "InfoBrush");
                ChecksumPillText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "InfoBrush");
                break;
            default:
                ChecksumPill.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "CardElevatedBrush");
                ChecksumPill.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "BorderSubtleBrush");
                ChecksumPillText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                break;
        }
    }

    private void ToggleDetails_Click(object sender, RoutedEventArgs e)
    {
        _detailsExpanded = !_detailsExpanded;
        DetailsGrid.Visibility = _detailsExpanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleDetailsBtn.Content = _detailsExpanded ? "Fewer details" : "More details";
        Height = _detailsExpanded ? 490 : 285;
    }

    private async void PauseResume_Click(object sender, RoutedEventArgs e)
    {
        if (_item.CanPause)
        {
            await _manager.PauseAsync(_item.Id);
        }
        else
        {
            await _manager.StartOrResumeAsync(_item.Id);
        }
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!_item.IsCompleted)
        {
            await _manager.PauseAsync(_item.Id);
        }

        Close();
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_item.Url);
        }
        catch
        {
        }
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e) => MainViewModel.OpenFile(_item.DestinationPath);
    private void OpenFolder_Click(object sender, RoutedEventArgs e) => MainViewModel.OpenFolder(_item.DestinationPath);

    protected override void OnClosed(EventArgs e)
    {
        _item.PropertyChanged -= OnItemPropertyChanged;
        base.OnClosed(e);
    }
}
