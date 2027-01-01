using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Flowpull.App.Services;

namespace Flowpull.App.Controls;

/// <summary>
/// Dual-mode violet-to-cyan area chart: compact sidebar sparkline or full 60s speed chart
/// with left-aligned Y-axis tick labels and glowing endpoint dot.
/// </summary>
public sealed class SpeedGraphControl : FrameworkElement
{
    public static readonly DependencyProperty IsCompactSparklineProperty =
        DependencyProperty.Register(
            nameof(IsCompactSparkline),
            typeof(bool),
            typeof(SpeedGraphControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SamplesProperty =
        DependencyProperty.Register(
            nameof(Samples),
            typeof(IReadOnlyList<double>),
            typeof(SpeedGraphControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PeakBpsProperty =
        DependencyProperty.Register(
            nameof(PeakBps),
            typeof(double),
            typeof(SpeedGraphControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly Typeface _monoTypeface = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private double[] _manualSamples = [];
    private double _manualPeak;

    public bool IsCompactSparkline
    {
        get => (bool)GetValue(IsCompactSparklineProperty);
        set => SetValue(IsCompactSparklineProperty, value);
    }

    public IReadOnlyList<double>? Samples
    {
        get => (IReadOnlyList<double>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public double PeakBps
    {
        get => (double)GetValue(PeakBpsProperty);
        set => SetValue(PeakBpsProperty, value);
    }

    public void UpdateSamples(IReadOnlyList<double> samples, double peakBps)
    {
        _manualSamples = samples.Count == 0 ? [] : [.. samples];
        _manualPeak = peakBps;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 8 || h <= 6)
        {
            return;
        }

        IReadOnlyList<double> data = Samples ?? _manualSamples;
        double peak = Math.Max(PeakBps, _manualPeak);

        Color primary = TryFindResource("ChartPrimaryColor") is Color c1 ? c1 : Color.FromRgb(0x7C, 0x78, 0xFF);
        Color secondary = TryFindResource("ChartSecondaryColor") is Color c2 ? c2 : Color.FromRgb(0x2F, 0xCB, 0xE6);
        Color gridColor = TryFindResource("ChartGridColor") is Color cg ? cg : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
        Color labelColor = TryFindResource("ChartLabelColor") is Color cl ? cl : Color.FromRgb(0x76, 0x7B, 0x8E);

        double maxVal = Math.Max(peak, 1024);
        foreach (double s in data)
        {
            if (s > maxVal)
            {
                maxVal = s;
            }
        }

        maxVal *= 1.18;

        double leftPad = IsCompactSparkline ? 0 : 58;
        double rightPad = IsCompactSparkline ? 2 : 8;
        double topPad = IsCompactSparkline ? 3 : 8;
        double bottomPad = IsCompactSparkline ? 2 : 6;
        double plotW = Math.Max(8, w - leftPad - rightPad);
        double plotH = Math.Max(6, h - topPad - bottomPad);

        if (!IsCompactSparkline)
        {
            var gridBrush = new SolidColorBrush(gridColor);
            gridBrush.Freeze();
            var gridPen = new Pen(gridBrush, 1.0);
            gridPen.Freeze();
            var lblBrush = new SolidColorBrush(labelColor);
            lblBrush.Freeze();
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            for (int i = 0; i < 3; i++)
            {
                double frac = i / 2.0;
                double y = topPad + (plotH * frac);
                dc.DrawLine(gridPen, new Point(leftPad, y), new Point(leftPad + plotW, y));

                double tickVal = maxVal * (1.0 - frac);
                string tickLabel = tickVal <= 1 ? "0" : FormatHelper.FormatSpeed(tickVal);
                var ft = new FormattedText(tickLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _monoTypeface, 9.5, lblBrush, dpi);
                dc.DrawText(ft, new Point(Math.Max(0, leftPad - ft.Width - 6), Math.Max(0, y - (ft.Height / 2.0))));
            }
        }

        if (data.Count < 2)
        {
            return;
        }

        double stepX = plotW / (data.Count - 1);
        var lineGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();
        Point lastPt = new(leftPad, topPad + plotH);

        using (var lineCtx = lineGeo.Open())
        using (var fillCtx = fillGeo.Open())
        {
            double firstY = topPad + plotH - (Math.Clamp(data[0] / maxVal, 0, 1) * plotH);
            var startPt = new Point(leftPad, firstY);
            lineCtx.BeginFigure(startPt, false, false);
            fillCtx.BeginFigure(new Point(leftPad, topPad + plotH), true, true);
            fillCtx.LineTo(startPt, false, false);

            for (int i = 1; i < data.Count; i++)
            {
                double x = leftPad + (i * stepX);
                double y = topPad + plotH - (Math.Clamp(data[i] / maxVal, 0, 1) * plotH);
                lastPt = new Point(x, y);
                lineCtx.LineTo(lastPt, true, true);
                fillCtx.LineTo(lastPt, false, true);
            }

            fillCtx.LineTo(new Point(leftPad + plotW, topPad + plotH), false, false);
        }

        lineGeo.Freeze();
        fillGeo.Freeze();

        var fillGrad = new LinearGradientBrush(
            Color.FromArgb(IsCompactSparkline ? (byte)75 : (byte)85, primary.R, primary.G, primary.B),
            Color.FromArgb(6, secondary.R, secondary.G, secondary.B),
            new Point(0, 0),
            new Point(0, 1));
        fillGrad.Freeze();

        var strokeGrad = new LinearGradientBrush(primary, secondary, new Point(0, 0), new Point(1, 0));
        strokeGrad.Freeze();
        var linePen = new Pen(strokeGrad, IsCompactSparkline ? 1.7 : 2.0) { LineJoin = PenLineJoin.Round };
        linePen.Freeze();

        dc.DrawGeometry(fillGrad, null, fillGeo);
        dc.DrawGeometry(null, linePen, lineGeo);

        if (!IsCompactSparkline && data[^1] > 0)
        {
            var glowBrush = new SolidColorBrush(Color.FromArgb(72, primary.R, primary.G, primary.B));
            glowBrush.Freeze();
            var dotBrush = new SolidColorBrush(primary);
            dotBrush.Freeze();
            dc.DrawEllipse(glowBrush, null, lastPt, 6, 6);
            dc.DrawEllipse(dotBrush, null, lastPt, 3, 3);
        }
    }
}
