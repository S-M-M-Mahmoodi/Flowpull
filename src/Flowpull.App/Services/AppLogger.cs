using System.IO;
using System.Text;

namespace Flowpull.App.Services;

/// <summary>
/// Minimal thread-safe rotating file logger writing to <c>%LocalAppData%\Flowpull\logs\flowpull.log</c>.
/// </summary>
public static class AppLogger
{
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private const int MaxArchives = 3;

    private static readonly object Gate = new();
    private static string? _logPath;

    public static void Initialize(string dataDirectory)
    {
        try
        {
            string logDir = Path.Combine(dataDirectory, "logs");
            Directory.CreateDirectory(logDir);
            _logPath = Path.Combine(logDir, "flowpull.log");
        }
        catch
        {
        }
    }

    public static void Info(string category, string message) => Write("INFO", category, message, null);
    public static void Warn(string category, string message, Exception? ex = null) => Write("WARN", category, message, ex);
    public static void Error(string category, string message, Exception? ex = null) => Write("ERROR", category, message, ex);

    private static void Write(string level, string category, string message, Exception? ex)
    {
        string path = _logPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Flowpull", "logs", "flowpull.log");

        lock (Gate)
        {
            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                RotateIfNeeded(path);

                var sb = new StringBuilder();
                sb.Append('[').Append(DateTimeOffset.Now.ToString("O")).Append("] [")
                  .Append(level).Append("] [").Append(category).Append("] ")
                  .AppendLine(message);
                if (ex is not null)
                {
                    sb.AppendLine(ex.ToString());
                }

                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
            }
        }
    }

    private static void RotateIfNeeded(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        var info = new FileInfo(path);
        if (info.Length < MaxLogBytes)
        {
            return;
        }

        for (int i = MaxArchives; i >= 1; i--)
        {
            string src = i == 1 ? path : $"{path}.{i - 1}";
            string dst = $"{path}.{i}";
            if (File.Exists(src))
            {
                File.Move(src, dst, overwrite: true);
            }
        }
    }
}
