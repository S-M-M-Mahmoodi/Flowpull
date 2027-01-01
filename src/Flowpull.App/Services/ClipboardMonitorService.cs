using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Flowpull.Core.Parsing;

namespace Flowpull.App.Services;

/// <summary>
/// Listens for native <c>WM_CLIPBOARDUPDATE</c> notifications without polling loops.
/// </summary>
public sealed class ClipboardMonitorService : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private readonly ClipboardUrlTracker _tracker = new();
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _disposed;

    public bool IsEnabled { get; set; } = true;
    public IReadOnlyList<string>? AllowedExtensions { get; set; }

    public event EventHandler<IReadOnlyList<Uri>>? UrlsDetected;

    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (_hwnd != IntPtr.Zero)
        {
            return;
        }

        _hwnd = new WindowInteropHelper(window).Handle;
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        AddClipboardFormatListener(_hwnd);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && IsEnabled && !_disposed)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    string text = Clipboard.GetText();
                    var urls = _tracker.ProcessClipboardText(text, AllowedExtensions, requireExtensionMatch: true);
                    if (urls.Count > 0)
                    {
                        UrlsDetected?.Invoke(this, urls);
                    }
                }
            }
            catch (COMException)
            {
                // Clipboard temporarily locked by another app; ignore cleanly.
            }
            catch
            {
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            try
            {
                RemoveClipboardFormatListener(_hwnd);
            }
            catch
            {
            }

            _hwndSource?.RemoveHook(WndProc);
            _hwnd = IntPtr.Zero;
        }
    }
}
