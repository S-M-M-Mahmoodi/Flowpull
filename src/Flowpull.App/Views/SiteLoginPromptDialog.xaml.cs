using System.Windows;
using Flowpull.App.Services;
using Flowpull.Engine.Models;

namespace Flowpull.App.Views;

public partial class SiteLoginPromptDialog : Window
{
    public SiteLoginPromptDialog(CredentialsRequestContext context)
    {
        InitializeComponent();
        Icon = BrandIconGenerator.CreateWindowIcon();
        SourceInitialized += (_, _) => DarkTitleBarHelper.Apply(this);

        HostText.Text = context.Url.Host;
        string schemePart = string.IsNullOrWhiteSpace(context.AuthScheme) ? "HTTP" : context.AuthScheme;
        string realmPart = string.IsNullOrWhiteSpace(context.Realm) ? string.Empty : $" · Realm: {context.Realm}";
        ChallengeText.Text = $"HTTP {context.HttpStatusCode} ({schemePart}){realmPart}";

        Loaded += (_, _) => UsernameTextBox.Focus();
    }

    public CredentialsPromptResult? Result { get; private set; }

    private void SignIn_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = string.Empty;
        string user = UsernameTextBox.Text.Trim();
        if (string.IsNullOrEmpty(user))
        {
            ErrorText.Text = "Username is required.";
            return;
        }

        Result = new CredentialsPromptResult(user, PasswordBox.Password, SaveForSiteCheck.IsChecked == true);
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
