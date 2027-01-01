using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Flowpull.App.Services;

/// <summary>
/// Loads Flowpull's embedded Nano Banana icon assets for window chrome and system tray,
/// with a safe programmatic fallback if resources are unavailable.
/// </summary>
public static class BrandIconGenerator
{
    private const string IconPngPackUri = "pack://application:,,,/Assets/Flowpull.png";
    private const string IconIcoPackUri = "pack://application:,,,/Assets/Flowpull.ico";

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    public static System.Drawing.Icon CreateTrayIcon(int size = 32)
    {
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri(IconIcoPackUri, UriKind.Absolute));
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                return new System.Drawing.Icon(stream, size, size);
            }
        }
        catch
        {
        }

        using var bmp = DrawFallbackBitmap(size);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = System.Drawing.Icon.FromHandle(hIcon);
            return (System.Drawing.Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public static ImageSource CreateWindowIcon(int size = 64)
    {
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri(IconPngPackUri, UriKind.Absolute));
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.StreamSource = stream;
                img.EndInit();
                img.Freeze();
                return img;
            }
        }
        catch
        {
        }

        using var bmp = DrawFallbackBitmap(size);
        IntPtr hBitmap = bmp.GetHbitmap();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(size, size));
            source.Freeze();
            return source;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    private static System.Drawing.Bitmap DrawFallbackBitmap(int size)
    {
        var bmp = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);

        float margin = size * 0.06f;
        float box = size - (margin * 2);
        float radius = size * 0.22f;

        using var bgPath = CreateRoundedRect(margin, margin, box, box, radius);
        using var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
            new System.Drawing.PointF(0, 0),
            new System.Drawing.PointF(size, size),
            System.Drawing.Color.FromArgb(255, 30, 41, 68),
            System.Drawing.Color.FromArgb(255, 16, 22, 38));
        g.FillPath(bgBrush, bgPath);

        using var borderPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(190, 94, 106, 210), Math.Max(1f, size * 0.05f));
        g.DrawPath(borderPen, bgPath);

        float cx = size * 0.5f;
        float strokeW = Math.Max(2f, size * 0.11f);

        using var arrowPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 56, 189, 248), strokeW)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round,
            LineJoin = System.Drawing.Drawing2D.LineJoin.Round
        };

        g.DrawLine(arrowPen, cx, size * 0.23f, cx, size * 0.58f);
        g.DrawLines(arrowPen,
        [
            new System.Drawing.PointF(cx - (size * 0.20f), size * 0.44f),
            new System.Drawing.PointF(cx, size * 0.62f),
            new System.Drawing.PointF(cx + (size * 0.20f), size * 0.44f)
        ]);

        using var basePen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 94, 106, 210), strokeW)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round
        };
        g.DrawLine(basePen, size * 0.26f, size * 0.77f, size * 0.74f, size * 0.77f);

        return bmp;
    }

    private static System.Drawing.Drawing2D.GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        float d = r * 2;
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
