using System.Windows;
using System.Windows.Controls;
using Flowpull.App.Services;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Core.Proxy;
using Flowpull.Engine.Models;

namespace Flowpull.App.Views;

public partial class ProxyRulesDialog : Window
{
    private readonly FlowpullDbStore _store;
    private List<ProxyRuleRow> _rows = [];
    private Guid? _editingId;
    private ProxyConfig _defaultProxy = ProxyConfig.System;

    public ProxyRulesDialog(FlowpullDbStore store)
    {
        InitializeComponent();
        _store = store;
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this);
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        var settings = await _store.GetSettingsAsync().ConfigureAwait(true);
        _defaultProxy = settings.DefaultProxy;
        var rules = await _store.GetAllProxyRulesAsync().ConfigureAwait(true);
        _rows = rules.Select(r => new ProxyRuleRow(r)).ToList();
        RulesGrid.ItemsSource = _rows;
        UpdateTestMatch();
    }

    private void RulesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not ProxyRuleRow row)
        {
            return;
        }

        var r = row.Rule;
        _editingId = r.Id;
        NameTextBox.Text = r.Name;
        PatternTextBox.Text = r.Pattern;
        PriorityTextBox.Text = r.Priority.ToString();
        EnabledCheck.IsChecked = r.IsEnabled;
        HostTextBox.Text = r.Proxy.Host ?? string.Empty;
        PortTextBox.Text = r.Proxy.Port > 0 ? r.Proxy.Port.ToString() : "8080";
        UserTextBox.Text = r.Proxy.Username ?? string.Empty;
        PassBox.Password = r.Proxy.Password ?? string.Empty;

        string targetTag = r.Proxy.Mode.ToString();
        foreach (ComboBoxItem item in ModeCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), targetTag, StringComparison.OrdinalIgnoreCase))
            {
                ModeCombo.SelectedItem = item;
                break;
            }
        }
    }

    private void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EndpointGrid is null)
        {
            return;
        }

        string tag = (ModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Http";
        EndpointGrid.IsEnabled = tag is "Http" or "Socks5";
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        RulesGrid.SelectedItem = null;
        _editingId = null;
        NameTextBox.Text = string.Empty;
        PatternTextBox.Text = "*.example.com";
        PriorityTextBox.Text = "10";
        EnabledCheck.IsChecked = true;
        HostTextBox.Text = string.Empty;
        PortTextBox.Text = "8080";
        UserTextBox.Text = string.Empty;
        PassBox.Password = string.Empty;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameTextBox.Text) || string.IsNullOrWhiteSpace(PatternTextBox.Text))
        {
            MessageBox.Show(this, "Name and Pattern are required.", "Proxy Rule", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(PriorityTextBox.Text.Trim(), out int priority))
        {
            priority = 10;
        }

        string tag = (ModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Http";
        ProxyConfig proxy;
        try
        {
            proxy = tag switch
            {
                "Direct" => ProxyConfig.Direct,
                "System" => ProxyConfig.System,
                "Http" => ProxyConfig.Http(HostTextBox.Text.Trim(), int.Parse(PortTextBox.Text.Trim()), EmptyToNull(UserTextBox.Text), EmptyToNull(PassBox.Password)),
                "Socks5" => ProxyConfig.Socks5(HostTextBox.Text.Trim(), int.Parse(PortTextBox.Text.Trim()), EmptyToNull(UserTextBox.Text), EmptyToNull(PassBox.Password)),
                _ => ProxyConfig.System
            };
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Invalid proxy endpoint: {ex.Message}", "Proxy Rule", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var rule = new ProxyRule(
            _editingId ?? Guid.NewGuid(),
            NameTextBox.Text.Trim(),
            PatternTextBox.Text.Trim(),
            priority,
            EnabledCheck.IsChecked == true,
            proxy,
            DateTimeOffset.UtcNow);

        await _store.UpsertProxyRuleAsync(rule).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_editingId is null)
        {
            return;
        }

        await _store.DeleteProxyRuleAsync(_editingId.Value).ConfigureAwait(true);
        New_Click(sender, e);
        await ReloadAsync().ConfigureAwait(true);
    }

    private void TestHostTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateTestMatch();

    private void UpdateTestMatch()
    {
        if (TestResultText is null)
        {
            return;
        }

        string raw = TestHostTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            TestResultText.Text = string.Empty;
            return;
        }

        Uri? uri = Uri.TryCreate(raw, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https"
            ? parsed
            : (Uri.TryCreate($"https://{raw}/", UriKind.Absolute, out var synthesized) ? synthesized : null);

        if (uri is null)
        {
            TestResultText.Text = "Invalid host/URL";
            return;
        }

        var result = ProxyRuleMatcher.Resolve(uri, _rows.Select(r => r.Rule), _defaultProxy);
        TestResultText.Text = result.MatchedRule is not null
            ? $"Match: {result.MatchedRule.Name} ({FormatHelper.FormatProxyBadge(result.Proxy)})"
            : $"No match → {FormatHelper.FormatProxyBadge(result.Proxy)}";
    }

    private static string? EmptyToNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private sealed class ProxyRuleRow(ProxyRule rule)
    {
        public ProxyRule Rule { get; } = rule;
        public int Priority => Rule.Priority;
        public bool IsEnabled => Rule.IsEnabled;
        public string Name => Rule.Name;
        public string Pattern => Rule.Pattern;
        public string ProxySummary => FormatHelper.FormatProxyBadge(Rule.Proxy);
    }
}
