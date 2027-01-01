using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Flowpull.App.Services;
using Flowpull.Core;
using Flowpull.Core.Models;
using Flowpull.Core.Proxy;
using Flowpull.Core.Verification;
using Flowpull.Engine.Models;
using Microsoft.Win32;

namespace Flowpull.App.Views;

public sealed record AddDownloadPrefill(
    Uri Url,
    string? FileName = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    Guid? QueueId = null,
    ProxyConfig? ProxyOverride = null);

public partial class AddDownloadDialog : Window
{
    private readonly DownloadManager _manager;
    private readonly AddDownloadPrefill? _prefill;
    private IReadOnlyList<ProxyRule> _rules = [];
    private IReadOnlyList<DownloadCategory> _categories = [];
    private AppSettings _settings = new();
    private CancellationTokenSource? _probeCts;
    private bool _userEditedFileName;
    private bool _isLoaded;

    public AddDownloadDialog(DownloadManager manager, Uri? prefillUrl = null)
        : this(manager, prefillUrl is not null ? new AddDownloadPrefill(prefillUrl) : null)
    {
    }

    public AddDownloadDialog(DownloadManager manager, AddDownloadPrefill? prefill)
    {
        InitializeComponent();
        _manager = manager;
        _prefill = prefill;
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this);

        if (_prefill is not null)
        {
            UrlTextBox.Text = _prefill.Url.AbsoluteUri;
            if (!string.IsNullOrWhiteSpace(_prefill.FileName))
            {
                FileNameTextBox.Text = _prefill.FileName;
            }
        }

        Loaded += async (_, _) => await LoadMetadataAsync();
        Closed += (_, _) => CancelPendingProbe();
        FileNameTextBox.TextChanged += (_, _) =>
        {
            if (FileNameTextBox.IsKeyboardFocusWithin)
            {
                _userEditedFileName = true;
            }
        };
    }

    public bool IsModeless { get; set; }
    public DownloadJob? CreatedJob { get; private set; }
    public event Action<DownloadJob>? DownloadAdded;

    private async Task LoadMetadataAsync()
    {
        _settings = await _manager.Store.GetSettingsAsync().ConfigureAwait(true);
        _rules = await _manager.Store.GetAllProxyRulesAsync().ConfigureAwait(true);
        var categories = await _manager.Store.GetAllCategoriesAsync().ConfigureAwait(true);
        _categories = categories;
        var queues = await _manager.Store.GetAllQueuesAsync().ConfigureAwait(true);

        MaxConnsTextBox.Text = _settings.DefaultMaxConnections.ToString();

        string? candidateName = !string.IsNullOrWhiteSpace(FileNameTextBox.Text)
            ? FileNameTextBox.Text.Trim()
            : (_prefill is not null ? Path.GetFileName(Uri.UnescapeDataString(_prefill.Url.AbsolutePath)) : null);

        var matchedCategory = FindMatchingCategory(candidateName, categories)
            ?? categories.FirstOrDefault(c => c.IsDefault)
            ?? categories.FirstOrDefault();

        CategoryCombo.ItemsSource = categories;
        CategoryCombo.SelectedItem = matchedCategory;

        SaveDirTextBox.Text = !string.IsNullOrWhiteSpace(matchedCategory?.SaveDirectory)
            ? matchedCategory.SaveDirectory!
            : _settings.DefaultDownloadDirectory;

        QueueCombo.ItemsSource = queues;
        QueueCombo.SelectedItem = (_prefill?.QueueId.HasValue == true
                ? queues.FirstOrDefault(q => q.Id == _prefill.QueueId.Value)
                : null)
            ?? queues.FirstOrDefault(q => q.IsDefault)
            ?? queues.FirstOrDefault();

        if (_prefill?.ProxyOverride is { } proxy)
        {
            string modeTag = proxy.Mode.ToString();
            foreach (ComboBoxItem item in ProxyModeCombo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), modeTag, StringComparison.OrdinalIgnoreCase))
                {
                    ProxyModeCombo.SelectedItem = item;
                    break;
                }
            }

            if (proxy.Mode is ProxyMode.Http or ProxyMode.Socks5)
            {
                ProxyHostTextBox.Text = proxy.Host ?? string.Empty;
                ProxyPortTextBox.Text = proxy.Port > 0 ? proxy.Port.ToString() : "8080";
                ProxyUserTextBox.Text = proxy.Username ?? string.Empty;
                ProxyPassBox.Password = proxy.Password ?? string.Empty;
            }
        }

        _isLoaded = true;
        UpdateMatchedRulePreview();
        if (_prefill is null)
        {
            UrlTextBox.Focus();
        }
        else
        {
            FileNameTextBox.Focus();
            FileNameTextBox.SelectAll();
            ScheduleServerProbe(immediate: true);
        }
    }

    private static DownloadCategory? FindMatchingCategory(string? fileName, IReadOnlyList<DownloadCategory> categories)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string lower = fileName.ToLowerInvariant();
        DownloadCategory? bestCategory = null;
        int bestLength = -1;

        foreach (var category in categories)
        {
            foreach (var rawExt in category.Extensions)
            {
                if (string.IsNullOrWhiteSpace(rawExt))
                {
                    continue;
                }

                string ext = rawExt.StartsWith('.') ? rawExt.ToLowerInvariant() : "." + rawExt.ToLowerInvariant();
                if (lower.EndsWith(ext, StringComparison.Ordinal) && ext.Length > bestLength)
                {
                    bestLength = ext.Length;
                    bestCategory = category;
                }
            }
        }

        return bestCategory;
    }

    private void UrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateMatchedRulePreview();
        if (_isLoaded)
        {
            ScheduleServerProbe(immediate: false);
        }
    }

    private void CancelPendingProbe()
    {
        var cts = _probeCts;
        _probeCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch
            {
            }
        }
    }

    private void ScheduleServerProbe(bool immediate)
    {
        CancelPendingProbe();
        if (ServerInfoText is null)
        {
            return;
        }

        if (!Uri.TryCreate(UrlTextBox.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            ServerInfoText.Text = string.Empty;
            return;
        }

        // Read UI proxy controls on the UI thread before spawning background probe.
        if (!TryBuildManualProxyOverride(out ProxyConfig? manualProxyOverride, out _))
        {
            ServerInfoText.Text = string.Empty;
            return;
        }

        var cts = new CancellationTokenSource();
        _probeCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                {
                    await Task.Delay(450, token).ConfigureAwait(false);
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        ServerInfoText.Text = "Probing server...";
                    }
                });

                var resolvedProxy = ProxyRuleMatcher.Resolve(uri, _rules, _settings.DefaultProxy, manualProxyOverride).Proxy;
                NetworkCredential? credentials = null;
                if (_prefill?.Headers is null || !_prefill.Headers.Keys.Any(k => k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))
                {
                    var login = await _manager.FindMatchingSiteLoginAsync(uri, token).ConfigureAwait(false);
                    if (login is not null)
                    {
                        credentials = new NetworkCredential(login.Username, login.Password);
                    }
                }

                var probeResult = await _manager.Engine.ProbeMetadataDetailedAsync(
                    uri,
                    resolvedProxy,
                    _prefill?.Headers,
                    credentials,
                    TimeSpan.FromSeconds(8),
                    token).ConfigureAwait(false);

                if (token.IsCancellationRequested)
                {
                    return;
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (probeResult.StatusCode == 401)
                    {
                        ServerInfoText.Text = string.IsNullOrWhiteSpace(probeResult.Realm)
                            ? "Authentication required (HTTP 401)"
                            : $"Authentication required (HTTP 401 · {probeResult.Realm})";
                        return;
                    }

                    var meta = probeResult.Metadata;
                    if (meta is null)
                    {
                        ServerInfoText.Text = string.Empty;
                        return;
                    }

                    var parts = new List<string>();
                    if (meta.TotalLength.HasValue && meta.TotalLength.Value > 0)
                    {
                        parts.Add($"Size: {FormatHelper.FormatBytes(meta.TotalLength.Value)}");
                    }

                    parts.Add(meta.SupportsRange ? "Resumable" : "Non-resumable");
                    if (!string.IsNullOrWhiteSpace(meta.SuggestedFileName))
                    {
                        parts.Add($"File: {meta.SuggestedFileName}");
                        if (!_userEditedFileName && string.IsNullOrWhiteSpace(FileNameTextBox.Text))
                        {
                            FileNameTextBox.Text = meta.SuggestedFileName;
                            var matched = FindMatchingCategory(meta.SuggestedFileName, _categories);
                            if (matched is not null)
                            {
                                CategoryCombo.SelectedItem = matched;
                                if (!string.IsNullOrWhiteSpace(matched.SaveDirectory))
                                {
                                    SaveDirTextBox.Text = matched.SaveDirectory;
                                }
                            }
                        }
                    }

                    ServerInfoText.Text = string.Join(" · ", parts);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                try
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!token.IsCancellationRequested)
                        {
                            ServerInfoText.Text = string.Empty;
                        }
                    });
                }
                catch
                {
                }
            }
        }, CancellationToken.None);
    }

    private void ProxyModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProxyFieldsGrid is null)
        {
            return;
        }

        string tag = (ProxyModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        ProxyFieldsGrid.IsEnabled = tag is "Http" or "Socks5";

        if (_isLoaded)
        {
            UpdateMatchedRulePreview();
            ScheduleServerProbe(immediate: false);
        }
    }

    private void ProxyField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoaded && ProxyFieldsGrid.IsEnabled)
        {
            UpdateMatchedRulePreview();
            ScheduleServerProbe(immediate: false);
        }
    }

    private bool TryBuildManualProxyOverride(out ProxyConfig? proxyOverride, out string? errorMessage)
    {
        proxyOverride = null;
        errorMessage = null;
        string tag = (ProxyModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        if (tag == "Auto")
        {
            return true;
        }

        try
        {
            proxyOverride = tag switch
            {
                "Direct" => ProxyConfig.Direct,
                "System" => ProxyConfig.System,
                "Http" => ProxyConfig.Http(ProxyHostTextBox.Text.Trim(), int.Parse(ProxyPortTextBox.Text.Trim()), EmptyToNull(ProxyUserTextBox.Text), EmptyToNull(ProxyPassBox.Password)),
                "Socks5" => ProxyConfig.Socks5(ProxyHostTextBox.Text.Trim(), int.Parse(ProxyPortTextBox.Text.Trim()), EmptyToNull(ProxyUserTextBox.Text), EmptyToNull(ProxyPassBox.Password)),
                _ => null
            };
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private void UpdateMatchedRulePreview()
    {
        if (MatchedRuleText is null)
        {
            return;
        }

        if (!Uri.TryCreate(UrlTextBox.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            MatchedRuleText.Text = string.Empty;
            return;
        }

        ProxyConfig? manualOverride = null;
        if (TryBuildManualProxyOverride(out var parsedOverride, out _))
        {
            manualOverride = parsedOverride;
        }

        var res = ProxyRuleMatcher.Resolve(uri, _rules, _settings.DefaultProxy, manualOverride);
        string text = res.IsManualOverride
            ? $"Proxy: {FormatHelper.FormatProxyBadge(res.Proxy)} (manual override)"
            : (res.MatchedRule is not null
                ? $"Auto-proxy rule matched: \"{res.MatchedRule.Name}\" → {FormatHelper.FormatProxyBadge(res.Proxy)}"
                : $"Proxy: {FormatHelper.FormatProxyBadge(res.Proxy)} (default)");
        if (_prefill?.Headers is { Count: > 0 })
        {
            text += " · Browser headers attached";
        }

        MatchedRuleText.Text = text;

        if (string.IsNullOrWhiteSpace(FileNameTextBox.Text))
        {
            string guessed = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(guessed))
            {
                FileNameTextBox.ToolTip = $"Detected: {guessed}";
            }
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Download Folder",
            InitialDirectory = Directory.Exists(SaveDirTextBox.Text) ? SaveDirTextBox.Text : _settings.DefaultDownloadDirectory
        };

        if (dialog.ShowDialog(this) == true)
        {
            SaveDirTextBox.Text = dialog.FolderName;
        }
    }

    private async void DownloadNow_Click(object sender, RoutedEventArgs e) => await SubmitAsync(startImmediately: true);
    private async void AddPaused_Click(object sender, RoutedEventArgs e) => await SubmitAsync(startImmediately: false);

    private async Task SubmitAsync(bool startImmediately)
    {
        ErrorText.Text = string.Empty;
        string rawUrl = UrlTextBox.Text.Trim();
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            ErrorText.Text = "Please enter a valid http:// or https:// URL.";
            return;
        }

        if (!int.TryParse(MaxConnsTextBox.Text.Trim(), out int maxConns) || maxConns < 1 || maxConns > 32)
        {
            ErrorText.Text = "Max connections must be between 1 and 32.";
            return;
        }

        if (!long.TryParse(RateLimitTextBox.Text.Trim(), out long kbLimit) || kbLimit < 0)
        {
            ErrorText.Text = "Speed limit must be 0 or a positive KB/s number.";
            return;
        }

        if (!TryBuildManualProxyOverride(out ProxyConfig? proxyOverride, out string? proxyError))
        {
            ErrorText.Text = $"Invalid proxy configuration: {proxyError}";
            return;
        }

        string? expectedChecksum = EmptyToNull(ChecksumTextBox.Text);
        if (expectedChecksum is not null &&
            !ChecksumVerifier.TryParseExpectedChecksum(expectedChecksum, out _, out expectedChecksum, out _, out string? checksumError))
        {
            ErrorText.Text = checksumError ?? "Invalid checksum format.";
            return;
        }

        var selectedCategory = CategoryCombo.SelectedItem as DownloadCategory;
        var selectedQueue = QueueCombo.SelectedItem as DownloadQueue;

        try
        {
            CancelPendingProbe();
            CreatedJob = await _manager.AddDownloadAsync(new AddDownloadOptions
            {
                Url = uri,
                FileName = EmptyToNull(FileNameTextBox.Text),
                DestinationDirectory = EmptyToNull(SaveDirTextBox.Text),
                CategoryId = selectedCategory?.Id,
                QueueId = selectedQueue?.Id,
                ProxyOverride = proxyOverride,
                Headers = _prefill?.Headers is { Count: > 0 }
                    ? new Dictionary<string, string>(_prefill.Headers, StringComparer.OrdinalIgnoreCase)
                    : null,
                MaxConnections = maxConns,
                PerDownloadRateLimitBytesPerSecond = kbLimit * 1024,
                ExpectedChecksum = expectedChecksum,
                StartImmediately = startImmediately
            }).ConfigureAwait(true);

            DownloadAdded?.Invoke(CreatedJob);
            if (!IsModeless)
            {
                DialogResult = true;
            }

            Close();
        }
        catch (Exception ex)
        {
            AppLogger.Error("AddDownload", ex.Message, ex);
            ErrorText.Text = $"Could not add download: {ex.Message}";
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!IsModeless)
        {
            DialogResult = false;
        }

        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (IsModeless && e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private static string? EmptyToNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
