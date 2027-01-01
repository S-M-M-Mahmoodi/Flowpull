namespace Flowpull.App.ViewModels;

public enum SidebarFilterKind
{
    All = 0,
    Active = 1,
    Queued = 2,
    Completed = 3,
    Paused = 4,
    Failed = 5,
    Category = 6,
    Queue = 7
}

public sealed class SidebarFilterItem : ObservableObject
{
    private int _count;
    private bool _isSelected;
    private string? _badgeText;

    public required string Title { get; init; }
    public required SidebarFilterKind Kind { get; init; }
    public string IconKey { get; init; } = "IconAll";
    public Guid? TargetId { get; init; }
    public bool IsQueueItem => Kind == SidebarFilterKind.Queue;

    public int Count
    {
        get => _count;
        set => SetProperty(ref _count, value);
    }

    public string? BadgeText
    {
        get => _badgeText;
        set => SetProperty(ref _badgeText, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
