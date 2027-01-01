using System.Windows;
using Flowpull.App.Services;
using Flowpull.Core;
using Flowpull.Engine.Models;

namespace Flowpull.App.Views;

public partial class RefreshLinkDialog : Window
{
    public RefreshLinkDialog(LinkRefreshRequest request)
    {
        InitializeComponent();
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this);

        FileNameText.Text = request.FileName;
        ProgressText.Text = request.TotalBytes.HasValue
            ? $"Downloaded: {FormatHelper.FormatBytes(request.DownloadedBytes)} / {FormatHelper.FormatBytes(request.TotalBytes.Value)} (existing progress will be preserved)"
            : $"Downloaded: {FormatHelper.FormatBytes(request.DownloadedBytes)}";
        ReasonText.Text = request.HttpStatusCode > 0
            ? $"Server returned HTTP {request.HttpStatusCode}. Provide a fresh URL for the exact same file to resume."
            : "Provide a fresh download URL for the exact same file to resume without losing progress.";
        CurrentUrlTextBox.Text = request.CurrentUrl.AbsoluteUri;

        try
        {
            if (Clipboard.ContainsText())
            {
                string clip = Clipboard.GetText().Trim();
                if (Uri.TryCreate(clip, UriKind.Absolute, out var clipUri) &&
                    clipUri.Scheme is "http" or "https" &&
                    !string.Equals(clipUri.AbsoluteUri, request.CurrentUrl.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
                {
                    NewUrlTextBox.Text = clipUri.AbsoluteUri;
                }
            }
        }
        catch
        {
        }

        Loaded += (_, _) =>
        {
            NewUrlTextBox.Focus();
            NewUrlTextBox.SelectAll();
        };
    }

    public LinkRefreshResult? Result { get; private set; }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = string.Empty;
        string raw = NewUrlTextBox.Text.Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            ErrorText.Text = "Please enter a valid http:// or https:// URL.";
            return;
        }

        Dictionary<string, string>? headers = null;
        string referer = RefererTextBox.Text.Trim();
        string cookie = CookieTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(referer) || !string.IsNullOrWhiteSpace(cookie))
        {
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(referer))
            {
                headers["Referer"] = referer;
            }

            if (!string.IsNullOrWhiteSpace(cookie))
            {
                headers["Cookie"] = cookie;
            }
        }

        Result = new LinkRefreshResult(uri, headers);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Result = null;
        DialogResult = false;
        Close();
    }
}
