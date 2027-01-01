using Flowpull.Engine.Models;

namespace Flowpull.App.Services;

public static class FormatHelper
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string FormatBytes(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value < 0)
        {
            return "—";
        }

        double value = bytes.Value;
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < Units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0 ? $"{value:F0} {Units[unitIndex]}" : $"{value:F2} {Units[unitIndex]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0.5)
        {
            return "—";
        }

        double value = bytesPerSecond;
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < Units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0 ? $"{value:F0} B/s" : $"{value:F1} {Units[unitIndex]}/s";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (!eta.HasValue || eta.Value <= TimeSpan.Zero)
        {
            return "—";
        }

        var t = eta.Value;
        if (t.TotalHours >= 1)
        {
            return $"{(int)t.TotalHours}h {t.Minutes:D2}m";
        }

        if (t.TotalMinutes >= 1)
        {
            return $"{t.Minutes}m {t.Seconds:D2}s";
        }

        return $"{Math.Max(1, t.Seconds)}s";
    }

    public static string FormatProxyBadge(ProxyConfig proxy) => proxy.Mode switch
    {
        ProxyMode.Direct => "Direct",
        ProxyMode.System => "System",
        ProxyMode.Http => "HTTP",
        ProxyMode.Socks5 => "SOCKS5",
        _ => "Auto"
    };

    public static string FormatProxyTooltip(ProxyConfig proxy) => proxy.Mode switch
    {
        ProxyMode.Direct => "Direct connection (no proxy)",
        ProxyMode.System => "System proxy settings",
        ProxyMode.Http => $"HTTP proxy: {proxy.Host}:{proxy.Port}{(proxy.HasCredentials ? " (auth)" : "")}",
        ProxyMode.Socks5 => $"SOCKS5 proxy: {proxy.Host}:{proxy.Port}{(proxy.HasCredentials ? " (auth)" : "")}",
        _ => "Proxy"
    };
}
