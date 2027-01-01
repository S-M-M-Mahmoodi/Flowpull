using Flowpull.Engine.Models;

namespace Flowpull.Core.Models;

/// <summary>
/// Persisted application-wide settings.
/// </summary>
public sealed record AppSettings
{
    public static readonly IReadOnlyList<string> DefaultClipboardExtensions =
    [
        ".zip", ".rar", ".7z", ".tar.gz", ".tar.xz", ".tar.bz2", ".tar", ".gz",
        ".exe", ".msi", ".msix", ".iso", ".img", ".pdf",
        ".mp4", ".mkv", ".avi", ".mov", ".webm",
        ".mp3", ".flac", ".wav",
        ".apk", ".deb", ".rpm", ".dmg", ".bin"
    ];

    public string DefaultDownloadDirectory { get; init; } = GetSystemDownloadsPath();
    public long GlobalRateLimitBytesPerSecond { get; init; }
    public int DefaultMaxConnections { get; init; } = DownloadRequest.DefaultMaxConnections;
    public int DefaultInitialConnections { get; init; } = DownloadRequest.DefaultInitialConnections;
    public long MinSplitSizeBytes { get; init; } = DownloadRequest.DefaultMinSplitSizeBytes;
    public bool ClipboardMonitorEnabled { get; init; } = true;
    public IReadOnlyList<string> ClipboardExtensions { get; init; } = DefaultClipboardExtensions;
    public bool ShowAddDialogOnBrowserCapture { get; init; } = true;
    public bool ShowProgressDialogOnStart { get; init; } = true;
    public bool StartMinimizedToTray { get; init; }
    public bool CloseToTray { get; init; } = true;
    public bool AutoStartOnWindowsBoot { get; init; }
    public bool AutoResumeInterruptedOnStartup { get; init; } = true;
    public bool CheckUpdatesOnStartup { get; init; } = true;
    public ProxyConfig DefaultProxy { get; init; } = ProxyConfig.System;

    public static string GetSystemDownloadsPath()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(AppContext.BaseDirectory, "Downloads");
        }

        return Path.Combine(userProfile, "Downloads");
    }
}
