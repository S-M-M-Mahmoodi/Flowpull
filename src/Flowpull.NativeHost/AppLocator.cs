using System.Diagnostics;

namespace Flowpull.NativeHost;

/// <summary>
/// Locates and launches the desktop <c>Flowpull.exe</c> process when the Named Pipe server is offline.
/// </summary>
public static class AppLocator
{
    public static string? ResolveFlowpullExePath()
    {
        string? envOverride = Environment.GetEnvironmentVariable("FLOWPULL_APP_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(envOverride))
        {
            return Path.GetFullPath(envOverride);
        }

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Flowpull.exe"),
            Path.Combine(baseDir, "..", "..", "..", "..", "Flowpull.App", "bin", "Release", "net10.0-windows", "Flowpull.exe"),
            Path.Combine(baseDir, "..", "..", "..", "..", "Flowpull.App", "bin", "Debug", "net10.0-windows", "Flowpull.exe")
        ];

        foreach (string candidate in candidates)
        {
            string full = Path.GetFullPath(candidate);
            if (File.Exists(full))
            {
                return full;
            }
        }

        return null;
    }

    public static Task<bool> TryLaunchAppAsync(bool startMinimized, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? exePath = ResolveFlowpullExePath();
        if (exePath is null)
        {
            return Task.FromResult(false);
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = startMinimized ? "--minimized" : string.Empty,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
            };

            var process = Process.Start(startInfo);
            return Task.FromResult(process is not null);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }
}
