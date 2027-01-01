using System.Windows;
using System.Windows.Controls;
using Flowpull.App.Services;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Core.Security;

namespace Flowpull.App.Views;

public partial class SiteLoginsDialog : Window
{
    private readonly FlowpullDbStore _store;
    private List<SiteLoginRow> _rows = [];
    private Guid? _editingId;

    public SiteLoginsDialog(FlowpullDbStore store)
    {
        InitializeComponent();
        _store = store;
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this);
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        var logins = await _store.GetAllSiteLoginsAsync().ConfigureAwait(true);
        _rows = logins.Select(l => new SiteLoginRow(l)).ToList();
        LoginsGrid.ItemsSource = _rows;
        UpdateTestMatch();
    }

    private void LoginsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LoginsGrid.SelectedItem is not SiteLoginRow row)
        {
            return;
        }

        var l = row.Login;
        _editingId = l.Id;
        NameTextBox.Text = l.Name;
        PatternTextBox.Text = l.HostPattern;
        UsernameTextBox.Text = l.Username;
        PasswordBox.Password = l.Password;
        EnabledCheck.IsChecked = l.IsEnabled;
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        LoginsGrid.SelectedItem = null;
        _editingId = null;
        NameTextBox.Text = string.Empty;
        PatternTextBox.Text = string.Empty;
        UsernameTextBox.Text = string.Empty;
        PasswordBox.Password = string.Empty;
        EnabledCheck.IsChecked = true;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        string pattern = PatternTextBox.Text.Trim();
        string username = UsernameTextBox.Text.Trim();
        if (!SiteLoginMatcher.IsValidHostPattern(pattern))
        {
            MessageBox.Show(this, "Please enter a valid host pattern (e.g. files.example.com or *.example.com). Bare wildcards like * are not allowed.", "Site Login", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (string.IsNullOrEmpty(username))
        {
            MessageBox.Show(this, "Username is required.", "Site Login", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string name = string.IsNullOrWhiteSpace(NameTextBox.Text) ? pattern : NameTextBox.Text.Trim();
        var login = new SiteLogin(
            _editingId ?? Guid.NewGuid(),
            name,
            pattern,
            username,
            PasswordBox.Password,
            EnabledCheck.IsChecked == true,
            DateTimeOffset.UtcNow);

        await _store.UpsertSiteLoginAsync(login).ConfigureAwait(true);
        await ReloadAsync().ConfigureAwait(true);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_editingId is null)
        {
            return;
        }

        await _store.DeleteSiteLoginAsync(_editingId.Value).ConfigureAwait(true);
        New_Click(sender, e);
        await ReloadAsync().ConfigureAwait(true);
    }

    private void TestUrlTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateTestMatch();

    private void UpdateTestMatch()
    {
        if (TestResultText is null)
        {
            return;
        }

        string raw = TestUrlTextBox.Text.Trim();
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
            TestResultText.Text = "Invalid URL";
            return;
        }

        var match = SiteLoginMatcher.FindBestMatch(uri, _rows.Select(r => r.Login));
        TestResultText.Text = match is not null
            ? $"Match: {match.Name} ({match.Username})"
            : "No matching login";
    }

    private sealed class SiteLoginRow(SiteLogin login)
    {
        public SiteLogin Login { get; } = login;
        public bool IsEnabled => Login.IsEnabled;
        public string Name => Login.Name;
        public string HostPattern => Login.HostPattern;
        public string Username => Login.Username;
    }
}
