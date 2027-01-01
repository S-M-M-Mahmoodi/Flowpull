using System.Windows;
using System.Windows.Media;
using Flowpull.Engine.Models;

namespace Flowpull.App.Controls;

/// <summary>
/// Flowpull's 8-stop spectrum segment map visualizing each worker's byte range live.
/// </summary>
public sealed class SegmentBarControl : FrameworkElement
{
    public static readonly Color[] SpectrumColors =
    [
        Color.FromRgb(0x8B, 0x7B, 0xFF), // Violet
        Color.FromRgb(0x6A, 0x8C, 0xFF), // Periwinkle
        Color.FromRgb(0x46, 0xA8, 0xFF), // Sky blue
        Color.FromRgb(0x2F, 0xCB, 0xE6), // Cyan
        Color.FromRgb(0x2E, 0xD3, 0xA9), // Mint teal
        Color.FromRgb(0x7A, 0xD6, 0x6A), // Lime green
        Color.FromRgb(0xF2, 0xC1, 0x4E), // Warm gold
        Color.FromRgb(0xFF, 0x7F, 0x8F)  // Coral rose
    ];

    private static readonly Brush[] SpectrumBrushes = CreateSpectrumBrushes();

    public static readonly DependencyProperty SegmentsProperty =
        DependencyProperty.Register(
            nameof(Segments),
            typeof(IReadOnlyList<SegmentCheckpoint>),
            typeof(SegmentBarControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TotalBytesProperty =
        DependencyProperty.Register(
            nameof(TotalBytes),
            typeof(long?),
            typeof(SegmentBarControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DownloadedBytesProperty =
        DependencyProperty.Register(
            nameof(DownloadedBytes),
            typeof(long),
            typeof(SegmentBarControl),
            new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static Color GetSegmentColor(int index) => SpectrumColors[Math.Abs(index) % SpectrumColors.Length];
    public static Brush GetSegmentBrush(int index) => SpectrumBrushes[Math.Abs(index) % SpectrumBrushes.Length];

    private static Brush[] CreateSpectrumBrushes()
    {
        var list = new Brush[SpectrumColors.Length];
        for (int i = 0; i < SpectrumColors.Length; i++)
        {
            list[i] = CreateFrozen(SpectrumColors[i].R, SpectrumColors[i].G, SpectrumColors[i].B);
        }

        return list;
    }

    private static Brush CreateFrozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public IReadOnlyList<SegmentCheckpoint>? Segments
    {
        get => (IReadOnlyList<SegmentCheckpoint>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public long? TotalBytes
    {
        get => (long?)GetValue(TotalBytesProperty);
        set => SetValue(TotalBytesProperty, value);
    }

    public long DownloadedBytes
    {
        get => (long)GetValue(DownloadedBytesProperty);
        set => SetValue(DownloadedBytesProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 4 || h <= 2)
        {
            return;
        }

        Brush trackBrush = TryFindResource("TrackBrush") as Brush ?? Brushes.DimGray;
        double radius = Math.Min(3.5, h / 2.0);
        const double gap = 2.5;

        var segments = Segments;
        long? total = TotalBytes;

        if (segments is { Count: > 0 } && total.HasValue && total.Value > 0)
        {
            double denom = total.Value;
            for (int i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                long segEnd = seg.End >= 0 ? seg.End : (long)denom - 1;
                double rawStart = Math.Clamp(seg.Start / denom, 0, 1) * w;
                double rawEnd = Math.Clamp((segEnd + 1) / denom, 0, 1) * w;
                double slotX = rawStart + (i == 0 ? 0 : gap / 2.0);
                double slotW = Math.Max(2, rawEnd - rawStart - (segments.Count > 1 ? gap : 0));

                dc.DrawRoundedRectangle(trackBrush, null, new Rect(slotX, 0, slotW, h), radius, radius);

                long posEnd = Math.Clamp(seg.Position, seg.Start, segEnd + 1);
                double segLength = Math.Max(1, segEnd - seg.Start + 1);
                double frac = Math.Clamp((posEnd - seg.Start) / segLength, 0, 1);
                if (frac > 0.002)
                {
                    double fillW = Math.Max(Math.Min(slotW, 2.5), slotW * frac);
                    Brush fill = seg.State == SegmentState.Failed
                        ? TryFindResource("DangerBrush") as Brush ?? GetSegmentBrush(seg.Id)
                        : GetSegmentBrush(seg.Id);
                    dc.DrawRoundedRectangle(fill, null, new Rect(slotX, 0, fillW, h), radius, radius);
                }
            }
        }
        else
        {
            dc.DrawRoundedRectangle(trackBrush, null, new Rect(0, 0, w, h), radius, radius);
            if (total.HasValue && total.Value > 0 && DownloadedBytes > 0)
            {
                double frac = Math.Clamp((double)DownloadedBytes / total.Value, 0, 1);
                var grad = new LinearGradientBrush(SpectrumColors[0], SpectrumColors[4], new Point(0, 0), new Point(1, 0));
                grad.Freeze();
                dc.DrawRoundedRectangle(grad, null, new Rect(0, 0, Math.Max(3, w * frac), h), radius, radius);
            }
        }
    }
}
