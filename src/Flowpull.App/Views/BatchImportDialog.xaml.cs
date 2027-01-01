using System.Windows;
using Flowpull.App.Services;
using Flowpull.Core;
using Flowpull.Core.Models;
using Flowpull.Core.Parsing;
using Microsoft.Win32;

namespace Flowpull.App.Views;

public partial class BatchImportDialog : Window
{
    private readonly DownloadManager _manager;
    private IReadOnlyList<Uri> _previewUrls = [];

    public BatchImportDialog(DownloadManager manager, IEnumerable<Uri>? prefillUrls = null)
    {
        InitializeComponent();
        _manager = manager;
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this);

        if (prefillUrls is not null)
        {
            var list = prefillUrls.Select(u => u.AbsoluteUri).ToList();
            if (list.Count > 0)
            {
                ImportTabs.SelectedIndex = 1;
                UrlListTextBox.Text = string.Join(Environment.NewLine, list);
            }
        }

        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var settings = await _manager.Store.GetSettingsAsync().ConfigureAwait(true);
        var queues = await _manager.Store.GetAllQueuesAsync().ConfigureAwait(true);
        var categories = await _manager.Store.GetAllCategoriesAsync().ConfigureAwait(true);

        SaveDirTextBox.Text = settings.DefaultDownloadDirectory;
        QueueCombo.ItemsSource = queues;
        QueueCombo.SelectedItem = queues.FirstOrDefault(q => q.IsDefault) ?? queues.FirstOrDefault();
        CategoryCombo.ItemsSource = categories;
        CategoryCombo.SelectedItem = categories.FirstOrDefault(c => c.IsDefault) ?? categories.FirstOrDefault();
    }

    private void PreviewPattern_Click(object sender, RoutedEventArgs e)
    {
        var result = ExpandPatternTab();
        _previewUrls = result.Urls;
        PreviewListBox.ItemsSource = result.Urls.Select(u => u.AbsoluteUri).ToList();

        if (result.Errors.Count > 0)
        {
            PreviewSummaryText.Text = string.Join(" | ", result.Errors);
            PreviewSummaryText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "DangerBrush");
        }
        else
        {
            PreviewSummaryText.Text = result.WasTruncated
                ? $"{result.Urls.Count} URL(s) generated (truncated at safety cap)."
                : $"{result.Urls.Count} URL(s) ready to import.";
            PreviewSummaryText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SuccessBrush");
        }
    }

    private BatchExpansionResult ExpandPatternTab()
    {
        string pattern = PatternTextBox.Text.Trim();
        if (pattern.Contains('*', StringComparison.Ordinal))
        {
            int step = int.TryParse(RangeStepTextBox.Text.Trim(), out int s) && s > 0 ? s : 1;
            int pad = int.TryParse(RangePadTextBox.Text.Trim(), out int p) && p >= 0 ? p : 0;
            return BatchUrlExpander.ExpandWildcardPattern(
                pattern,
                new BatchPatternRange(RangeStartTextBox.Text.Trim(), RangeEndTextBox.Text.Trim(), step, pad));
        }

        return BatchUrlExpander.ExpandInlinePattern(pattern);
    }

    private async void ImportTxt_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import URL List",
            Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            var result = await BatchUrlExpander.ParseUrlListFileAsync(dialog.FileName).ConfigureAwait(true);
            UrlListTextBox.Text = string.Join(Environment.NewLine, result.Urls.Select(u => u.AbsoluteUri));
        }
    }

    private async void ImportAll_Click(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<Uri> urls;
        if (ImportTabs.SelectedIndex == 0)
        {
            urls = _previewUrls.Count > 0 ? _previewUrls : ExpandPatternTab().Urls;
        }
        else
        {
            urls = BatchUrlExpander.ParseUrlList(UrlListTextBox.Text).Urls;
        }

        if (urls.Count == 0)
        {
            MessageBox.Show(this, "No valid HTTP/HTTPS URLs to import.", "Batch Import", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selectedQueue = QueueCombo.SelectedItem as DownloadQueue;
        var selectedCategory = CategoryCombo.SelectedItem as DownloadCategory;
        bool startNow = StartImmediatelyCheck.IsChecked == true;
        string? saveDir = string.IsNullOrWhiteSpace(SaveDirTextBox.Text) ? null : SaveDirTextBox.Text.Trim();

        foreach (var uri in urls)
        {
            await _manager.AddDownloadAsync(new AddDownloadOptions
            {
                Url = uri,
                QueueId = selectedQueue?.Id,
                CategoryId = selectedCategory?.Id,
                DestinationDirectory = saveDir,
                StartImmediately = startNow
            }).ConfigureAwait(true);
        }

        DialogResult = true;
        Close();
    }
}
