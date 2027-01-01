namespace Flowpull.App.Services;

/// <summary>
/// System tray icon manager using WinForms NotifyIcon with explicit hide-before-dispose cleanup.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly System.Drawing.Icon _icon;
    private readonly System.Windows.Forms.ContextMenuStrip _menu;
    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private bool _disposed;

    public TrayIconManager(
        Action onShow,
        Action onAddDownload,
        Action onPauseAll,
        Action onResumeAll,
        Action onExit)
    {
        _icon = BrandIconGenerator.CreateTrayIcon(32);
        _menu = new System.Windows.Forms.ContextMenuStrip();

        _menu.Items.Add("Show Flowpull", null, (_, _) => onShow());
        _menu.Items.Add("Add Download...", null, (_, _) => onAddDownload());
        _menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _menu.Items.Add("Pause All", null, (_, _) => onPauseAll());
        _menu.Items.Add("Resume All", null, (_, _) => onResumeAll());
        _menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _menu.Items.Add("Exit Flowpull", null, (_, _) => onExit());

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _icon,
            Text = "Flowpull",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => onShow();
    }

    public void UpdateTooltip(string text)
    {
        if (_disposed || string.IsNullOrEmpty(text))
        {
            return;
        }

        _notifyIcon.Text = text.Length <= 63 ? text : text[..63];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Dispose();
        }
        finally
        {
            _menu.Dispose();
            _icon.Dispose();
        }
    }
}
