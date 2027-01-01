using System.Windows.Media;
using Flowpull.App.Controls;
using Flowpull.App.Services;
using Flowpull.Engine.Models;

namespace Flowpull.App.ViewModels;

public sealed class SegmentRowViewModel
{
    public SegmentRowViewModel(int displayIndex, SegmentCheckpoint checkpoint)
    {
        Id = checkpoint.Id;
        IndexLabel = displayIndex.ToString("D2");
        long end = checkpoint.End >= 0 ? checkpoint.End : checkpoint.Position;
        long total = Math.Max(1, end - checkpoint.Start + 1);
        long downloaded = Math.Clamp(checkpoint.Position - checkpoint.Start, 0, total);
        ProgressPercent = Math.Clamp((double)downloaded * 100.0 / total, 0, 100);
        RangeText = checkpoint.End >= 0
            ? $"{FormatHelper.FormatBytes(checkpoint.Start)} – {FormatHelper.FormatBytes(checkpoint.End)}"
            : $"{FormatHelper.FormatBytes(checkpoint.Position)}";
        StateText = checkpoint.State switch
        {
            SegmentState.Completed => "Done",
            SegmentState.Active => $"{ProgressPercent:F0}%",
            SegmentState.Failed => "Error",
            _ => "Wait"
        };
        BarBrush = SegmentBarControl.GetSegmentBrush(checkpoint.Id);
    }

    public int Id { get; }
    public string IndexLabel { get; }
    public double ProgressPercent { get; }
    public string RangeText { get; }
    public string StateText { get; }
    public Brush BarBrush { get; }
}
