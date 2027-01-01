using System.IO;
using System.Windows;
using System.Windows.Controls;
using Flowpull.App.Services;
using Flowpull.App.ViewModels;
using Flowpull.Core;
using Flowpull.Core.Models;
using Flowpull.Engine.Models;
using Microsoft.Win32;

namespace Flowpull.App.Views;

public partial class SettingsDialog : Window
{
    private readonly MainViewModel _mainVm;
    private readonly DownloadManager _manager;

    public SettingsDialog(MainViewModel mainVm)
    {
        InitializeComponent();
        _mainVm = mainVm;
        _manager = mainVm.Manager;
        DataContext = mainVm;
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this);
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var s = await _manager.Store.GetSettingsAsync().ConfigureAwait(true);
        DefaultDirTextBox.Text = s.DefaultDownloadDirectory;
        ShowAddOnBrowserCaptureCheck.IsChecked = s.ShowAddDialogOnBrowserCapture;
        AutoResumeCheck.IsChecked = s.AutoResumeInterruptedOnStartup;
        ShowProgressCheck.IsChecked = s.ShowProgressDialogOnStart;
        StartMinimizedCheck.IsChecked = s.StartMinimizedToTray;
        CloseToTrayCheck.IsChecked = s.CloseToTray;
        AutoStartCheck.IsChecked = s.AutoStartOnWindowsBoot;
        CheckUpdatesOnStartupCheck.IsChecked = s.CheckUpdatesOnStartup;

        GlobalLimitTextBox.Text = (s.GlobalRateLimitBytesPerSecond / 1024).ToString();
        MinSplitTextBox.Text = (s.MinSplitSizeBytes / 1024).ToString();
        InitialConnsTextBox.Text = s.DefaultInitialConnections.ToString();
        MaxConnsTextBox.Text = s.DefaultMaxConnections.ToString();

        ClipboardEnabledCheck.IsChecked = s.ClipboardMonitorEnabled;
        ClipboardExtsTextBox.Text = string.Join(", ", s.ClipboardExtensions);

        ProxyHostTextBox.Text = s.DefaultProxy.Host ?? string.Empty;
        ProxyPortTextBox.Text = s.DefaultProxy.Port > 0 ? s.DefaultProxy.Port.ToString() : "8080";
        ProxyUserTextBox.Text = s.DefaultProxy.Username ?? string.Empty;
        ProxyPassBox.Password = s.DefaultProxy.Password ?? string.Empty;
        foreach (ComboBoxItem item in ProxyModeCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), s.DefaultProxy.Mode.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                ProxyModeCombo.SelectedItem = item;
                break;
            }
        }
    }

    private void ProxyModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProxyEndpointGrid is null)
        {
            return;
        }

        string tag = (ProxyModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "System";
        ProxyEndpointGrid.IsEnabled = tag is "Http" or "Socks5";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Default Download Folder",
            InitialDirectory = Directory.Exists(DefaultDirTextBox.Text) ? DefaultDirTextBox.Text : AppSettings.GetSystemDownloadsPath()
        };

        if (dialog.ShowDialog(this) == true)
        {
            DefaultDirTextBox.Text = dialog.FolderName;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        long globalKb = long.TryParse(GlobalLimitTextBox.Text.Trim(), out long gl) && gl >= 0 ? gl : 0;
        long minSplitKb = long.TryParse(MinSplitTextBox.Text.Trim(), out long ms) && ms >= 64 ? ms : 512;
        int initConns = int.TryParse(InitialConnsTextBox.Text.Trim(), out int ic) ? Math.Clamp(ic, 1, 32) : 4;
        int maxConns = int.TryParse(MaxConnsTextBox.Text.Trim(), out int mc) ? Math.Clamp(mc, initConns, 32) : Math.Max(initConns, 8);

        string tag = (ProxyModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "System";
        ProxyConfig defaultProxy;
        try
        {
            defaultProxy = tag switch
            {
                "Direct" => ProxyConfig.Direct,
                "System" => ProxyConfig.System,
                "Http" => ProxyConfig.Http(ProxyHostTextBox.Text.Trim(), int.Parse(ProxyPortTextBox.Text.Trim()), EmptyToNull(ProxyUserTextBox.Text), EmptyToNull(ProxyPassBox.Password)),
                "Socks5" => ProxyConfig.Socks5(ProxyHostTextBox.Text.Trim(), int.Parse(ProxyPortTextBox.Text.Trim()), EmptyToNull(ProxyUserTextBox.Text), EmptyToNull(ProxyPassBox.Password)),
                _ => ProxyConfig.System
            };
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Invalid default proxy: {ex.Message}", "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var exts = ClipboardExtsTextBox.Text
            .Split([',', ';', '\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.StartsWith('.') ? x.ToLowerInvariant() : "." + x.ToLowerInvariant())
            .Distinct()
            .ToList();

        bool autoStart = AutoStartCheck.IsChecked == true;
        var updated = new AppSettings
        {
            DefaultDownloadDirectory = string.IsNullOrWhiteSpace(DefaultDirTextBox.Text) ? AppSettings.GetSystemDownloadsPath() : DefaultDirTextBox.Text.Trim(),
            GlobalRateLimitBytesPerSecond = globalKb * 1024,
            DefaultInitialConnections = initConns,
            DefaultMaxConnections = maxConns,
            MinSplitSizeBytes = minSplitKb * 1024,
            ClipboardMonitorEnabled = ClipboardEnabledCheck.IsChecked == true,
            ClipboardExtensions = exts.Count > 0 ? exts : AppSettings.DefaultClipboardExtensions,
            ShowAddDialogOnBrowserCapture = ShowAddOnBrowserCaptureCheck.IsChecked == true,
            AutoResumeInterruptedOnStartup = AutoResumeCheck.IsChecked == true,
            ShowProgressDialogOnStart = ShowProgressCheck.IsChecked == true,
            StartMinimizedToTray = StartMinimizedCheck.IsChecked == true,
            CloseToTray = CloseToTrayCheck.IsChecked == true,
            AutoStartOnWindowsBoot = autoStart,
            CheckUpdatesOnStartup = CheckUpdatesOnStartupCheck.IsChecked == true,
            DefaultProxy = defaultProxy
        };

        await _manager.Store.SaveSettingsAsync(updated).ConfigureAwait(true);
        _manager.GlobalRateLimiter.UpdateLimit(updated.GlobalRateLimitBytesPerSecond);
        StartupRegistrationHelper.SetEnabled(autoStart);

        DialogResult = true;
        Close();
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e) =>
        await _mainVm.CheckForUpdatesAsync(silent: false).ConfigureAwait(true);

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e) =>
        await _mainVm.InstallAvailableUpdateAsync().ConfigureAwait(true);

    private void OpenReleases_Click(object sender, RoutedEventArgs e) =>
        _mainVm.OpenUpdateReleasePage();

    private void ManageSiteLogins_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SiteLoginsDialog(_manager.Store) { Owner = this };
        dlg.ShowDialog();
    }

    private static string? EmptyToNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
